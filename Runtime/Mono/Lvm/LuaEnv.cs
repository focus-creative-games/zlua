// Copyright 2026 Code Philosophy
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using ZLua.Emit;
using ZLua.Marshaling;
using ZLua.Mt;
using ZLua.Utils;

namespace ZLua.Lvm
{
    public sealed class LuaEnv : IDisposable
    {
        private static readonly LuaCSFunction s_print = Print;
        private static readonly LuaCSFunction s_loadModule = LoadModule;
        private static LuaEnv s_activeEnv;

        private readonly List<int> _freePendingRefs = new List<int>();
        private readonly Dictionary<string, int> _moduleRefs = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _moduleFunctionRefs = new Dictionary<string, int>(StringComparer.Ordinal);
        private IntPtr _state;
        private Func<string, object> _moduleLoader;
        private bool _disposed;
        private int _errorHandlerRef = LuaConsts.LuaNoRef;
        private int _moduleLookupRef = LuaConsts.LuaNoRef;
        private int _displayStringRef = LuaConsts.LuaNoRef;
        private int _printTracebackRef = LuaConsts.LuaNoRef;
        private bool _printRegistered;
        private bool _moduleLoaderHooksInstalled;
        private bool _emmyDebuggerStarted;

        public IntPtr L
        {
            get
            {
                LuaMainThread.EnsureMainThread();
                EnsureNotDisposed();
                if (_state == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Lua state is not created.");
                }

                return _state;
            }
        }

        internal static LuaEnv Active => s_activeEnv;

        internal bool IsAlive => !_disposed && _state != IntPtr.Zero;

        internal int ErrorHandlerRef => EnsureErrorHandlerRef();

        public LuaEnv()
        {
            LuaMainThread.EnsureMainThread();
            _state = LuaDll.luaL_newstate();
            if (_state == IntPtr.Zero)
            {
                throw new InvalidOperationException("Failed to create lua_State.");
            }

            // Load Lua DLL first, then bind JIT mono gate (no-op on PUC-Rio).
            LuaCallbackGate.EnsureInitialized();

            LuaDll.luaL_openlibs(_state);
            RegisterPrint();
            ObjectRegistry.Initialize(_state);
            StructRegistry.Initialize(_state);
            MetaTableCache.Initialize(_state);
            TypeMemberLuaIndexer.EnsureLoaded(_state);
            s_activeEnv = this;
        }

        public void SetModuleLoader(Func<string, object> moduleLoader)
        {
            LuaMainThread.EnsureMainThread();
            _moduleLoader = moduleLoader;
            s_activeEnv = this;
            if (moduleLoader != null)
            {
                InstallModuleLoaderHooks();
            }
        }

        public Func<string, object> ModuleLoader => _moduleLoader;

        public void LoadBuiltinGlobals()
        {
            DoStringIgnoreResult(BuiltinScripts.Load("globals.lua"));
            EnsureErrorHandlerRef();
        }

        public void LoadBuiltinZLuaLib()
        {
            DoStringIgnoreResult(BuiltinScripts.Load("zlualib.lua"));
        }

        public void EnsureBuiltinZLuaLib()
        {
            if (HasZLuaTypesTable())
            {
                return;
            }

            LoadBuiltinZLuaLib();
            if (!HasZLuaTypesTable())
            {
                throw new InvalidOperationException("zlua.types was not initialized after loading zlualib.lua");
            }
        }

        /// <summary>
        /// Inject EmmyLua <c>emmy_core</c> (Editor only). Missing series/platform dir → log and return (no throw).
        /// See spec build/04-EMMYLUA-DEBUGGER.
        /// </summary>
        public void StartDebugger(int port = 9966, bool waitIde = false)
        {
            LuaMainThread.EnsureMainThread();
            if (_emmyDebuggerStarted)
            {
                return;
            }

            if (!EmmyLuaDebugger.TryResolveNativeDir(out string nativeDir, out string cpathExt, out string missingPath))
            {
                Debug.LogError(
                    "[ZLua] EmmyLua debugger skipped: native plugin directory not found for series '"
                    + EmmyLuaDebugger.SeriesFolderName
                    + "'. Expected: "
                    + missingPath
                    + ". Windows ships series folders under Plugins/emmylua/; for missing platforms see "
                    + "https://github.com/EmmyLua/EmmyLuaDebugger and place under Plugins/emmylua/"
                    + EmmyLuaDebugger.SeriesFolderName
                    + "/<platform>/ (see spec build/04-EMMYLUA-DEBUGGER).");
                return;
            }

            try
            {
                string chunk = EmmyLuaDebugger.BuildInitChunk(nativeDir, cpathExt, port, waitIde);
                DoStringIgnoreResult(chunk);
                _emmyDebuggerStarted = true;
                Debug.Log(
                    "[ZLua] EmmyLua debugger listening on 127.0.0.1:"
                    + port
                    + (waitIde ? " (waitIDE)" : string.Empty)
                    + " — series "
                    + EmmyLuaDebugger.SeriesFolderName);
            }
            catch (Exception ex)
            {
                Debug.LogError("[ZLua] EmmyLua debugger failed to start:\n" + ex.Message);
            }
        }

        public void EnsureModuleLoaded(string moduleName)
        {
            LuaMainThread.EnsureMainThread();
            if (string.IsNullOrWhiteSpace(moduleName) || _moduleRefs.ContainsKey(moduleName))
            {
                return;
            }

            if (_moduleLoader == null)
            {
                throw new InvalidOperationException("Lua module loader is not configured.");
            }

            int oldTop = LuaDll.lua_gettop(L);
            LuaPrintBuffer.EnterManagedPcall();
            try
            {
                // Stack: [errhandler, require, moduleName] — errfunc so failures include Lua traceback.
                PushErrorHandler(L);
                int errFunc = oldTop + 1;

                LuaDataType requireType = LuaDll.lua_getglobal(L, "require");
                if (requireType != LuaDataType.Function)
                {
                    throw new InvalidOperationException("Lua global 'require' is not available.");
                }

                LuaDll.lua_pushstring(L, moduleName);
                int execResult = LuaDll.lua_pcall(L, 1, 1, errFunc);
                if (execResult != 0)
                {
                    string error = LuaDllExtension.FormatErrorObject(L, -1);
                    throw new LuaScriptException($"Error requiring lua module '{moduleName}': {error}");
                }

                LuaDll.lua_remove(L, errFunc);

                if (LuaDll.lua_type(L, -1) != LuaDataType.Table)
                {
                    throw new LuaScriptException($"Lua module '{moduleName}' must return a table.");
                }

                LuaDll.lua_pushvalue(L, -1);
                _moduleRefs[moduleName] = LuaDll.luaL_ref(L, LuaConsts.LuaRegistryIndex);
            }
            finally
            {
                LuaDll.lua_settop(L, oldTop);
                LuaPrintBuffer.LeaveManagedPcall();
            }
        }

        public int GetOrCreateModuleFunctionRef(string moduleName, string methodName)
        {
            LuaMainThread.EnsureMainThread();
            string key = moduleName + "::" + methodName;
            if (_moduleFunctionRefs.TryGetValue(key, out int cachedRef))
            {
                return cachedRef;
            }

            if (!_moduleRefs.TryGetValue(moduleName, out int moduleRef))
            {
                throw new InvalidOperationException($"Lua module '{moduleName}' is not loaded.");
            }

            int oldTop = LuaDll.lua_gettop(L);
            LuaPrintBuffer.EnterManagedPcall();
            try
            {
                // Keep __index inside Lua's protected call, including on LuaJIT.
                if (_moduleLookupRef == LuaConsts.LuaNoRef)
                {
                    if (LuaDllExtension.loadstring(L, "local module, key = ... return module[key]") != 0)
                    {
                        throw new LuaScriptException(LuaDllExtension.FormatErrorObject(L, -1));
                    }

                    _moduleLookupRef = LuaDll.luaL_ref(L, LuaConsts.LuaRegistryIndex);
                }

                PushErrorHandler(L);
                LuaDll.lua_rawgeti(L, LuaConsts.LuaRegistryIndex, _moduleLookupRef);
                LuaDll.lua_rawgeti(L, LuaConsts.LuaRegistryIndex, moduleRef);
                LuaDll.lua_pushstring(L, methodName);
                if (LuaDll.lua_pcall(L, 2, 1, oldTop + 1) != 0)
                {
                    string error = LuaDllExtension.FormatErrorObject(L, -1);
                    throw new LuaScriptException($"Error resolving Lua function '{moduleName}.{methodName}': {error}");
                }

                if (LuaDll.lua_type(L, -1) != LuaDataType.Function)
                {
                    throw new LuaScriptException($"Lua function '{moduleName}.{methodName}' not found.");
                }

                int functionRef = LuaDll.luaL_ref(L, LuaConsts.LuaRegistryIndex);
                _moduleFunctionRefs[key] = functionRef;
                return functionRef;
            }
            finally
            {
                LuaDll.lua_settop(L, oldTop);
                LuaPrintBuffer.LeaveManagedPcall();
            }
        }

        public void DoStringIgnoreResult(string chunk)
        {
            LuaMainThread.EnsureMainThread();
            // Internal init only (before/around ErrFunc registration); no errfunc — not a public API path.
            int oldTop = LuaDll.lua_gettop(L);
            LuaPrintBuffer.EnterManagedPcall();
            try
            {
                int result = LuaDllExtension.dostring(L, chunk);
                if (result != 0)
                {
                    string error = LuaDllExtension.FormatErrorObject(L, -1);
                    throw new LuaScriptException(error);
                }
            }
            finally
            {
                LuaDll.lua_settop(L, oldTop);
                LuaPrintBuffer.LeaveManagedPcall();
            }
        }

        public void AddPendingRef(int refIndex)
        {
            lock (_freePendingRefs)
            {
                _freePendingRefs.Add(refIndex);
            }
        }

        public void ProcessPendingRefReleases()
        {
            LuaMainThread.EnsureMainThread();
            lock (_freePendingRefs)
            {
                if (_freePendingRefs.Count == 0 || !IsAlive)
                {
                    _freePendingRefs.Clear();
                    return;
                }

                foreach (int refIndex in _freePendingRefs)
                {
                    LuaDll.luaL_unref(_state, LuaConsts.LuaRegistryIndex, refIndex);
                }

                _freePendingRefs.Clear();
            }
        }

        internal int EnsureErrorHandlerRef()
        {
            if (_errorHandlerRef != LuaConsts.LuaNoRef)
            {
                return _errorHandlerRef;
            }

            int oldTop = LuaDll.lua_gettop(L);
            try
            {
                LuaDataType handlerType = LuaDll.lua_getglobal(L, "__zluaErrorHandler");
                if (handlerType != LuaDataType.Function)
                {
                    throw new InvalidOperationException("Lua global '__zluaErrorHandler' is not available.");
                }

                _errorHandlerRef = LuaDll.luaL_ref(L, LuaConsts.LuaRegistryIndex);
                return _errorHandlerRef;
            }
            finally
            {
                LuaDll.lua_settop(L, oldTop);
            }
        }

        internal void PushErrorHandler(IntPtr luaState)
        {
            LuaDll.lua_rawgeti(luaState, LuaConsts.LuaRegistryIndex, EnsureErrorHandlerRef());
        }

        internal void PushDisplayStringFunction(IntPtr luaState)
        {
            LuaDll.lua_rawgeti(luaState, LuaConsts.LuaRegistryIndex, _displayStringRef);
        }

        internal void PushPrintTracebackFunction(IntPtr luaState)
        {
            LuaDll.lua_rawgeti(luaState, LuaConsts.LuaRegistryIndex, _printTracebackRef);
        }

        public void Dispose()
        {
            LuaMainThread.EnsureMainThread();
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_state != IntPtr.Zero)
            {
                LuaPrintBuffer.ForceFlushAll();
                ProcessPendingRefReleases();

                foreach (int functionRef in _moduleFunctionRefs.Values)
                {
                    LuaDll.luaL_unref(_state, LuaConsts.LuaRegistryIndex, functionRef);
                }

                _moduleFunctionRefs.Clear();

                foreach (int moduleRef in _moduleRefs.Values)
                {
                    LuaDll.luaL_unref(_state, LuaConsts.LuaRegistryIndex, moduleRef);
                }

                _moduleRefs.Clear();

                TypeMemberLuaIndexer.Shutdown(_state);
                MetaTableCache.Shutdown(_state);
                StructRegistry.Shutdown(_state);
                ObjectRegistry.Shutdown(_state);
                // State-local caches / bindings that must not survive lua_close / Reset.
                TypeRegistry.Shutdown();
                MethodEmitter.Shutdown();
                MetaBinding.Shutdown();
                CompositeSpecialized.Shutdown();
                ClosurePin.Shutdown();
                StructOpaqueScope.Shutdown();

                if (_errorHandlerRef != LuaConsts.LuaNoRef)
                {
                    LuaDll.luaL_unref(_state, LuaConsts.LuaRegistryIndex, _errorHandlerRef);
                    _errorHandlerRef = LuaConsts.LuaNoRef;
                }

                // Keep tostring available to __gc callbacks that print during lua_close.
                // Closing the registry releases the cached function as well.
                LuaDll.lua_close(_state);
                _displayStringRef = LuaConsts.LuaNoRef;
                _printTracebackRef = LuaConsts.LuaNoRef;
                _state = IntPtr.Zero;
            }

            if (s_activeEnv == this)
            {
                s_activeEnv = null;
            }

            GC.SuppressFinalize(this);
        }

        ~LuaEnv()
        {
            Dispose();
        }

        private bool HasZLuaTypesTable()
        {
            int oldTop = LuaDll.lua_gettop(L);
            try
            {
                LuaDataType zluaType = LuaDll.lua_getglobal(L, "zlua");
                if (zluaType != LuaDataType.Table)
                {
                    return false;
                }

                LuaDataType typesType = LuaDll.lua_getfield(L, -1, "types");
                return typesType == LuaDataType.Table;
            }
            finally
            {
                LuaDll.lua_settop(L, oldTop);
            }
        }

        private void RegisterPrint()
        {
            if (_printRegistered)
            {
                return;
            }

            // Capture the native base-library function before scripts can replace globals.
            LuaDll.lua_getglobal(_state, "tostring");
            _displayStringRef = LuaDll.luaL_ref(_state, LuaConsts.LuaRegistryIndex);
            LuaDll.lua_getglobal(_state, "debug");
            LuaDll.lua_getfield(_state, -1, "traceback");
            _printTracebackRef = LuaDll.luaL_ref(_state, LuaConsts.LuaRegistryIndex);
            LuaDll.lua_pop(_state, 1);
            LuaDllExtension.RegisterCallback(_state, "print", s_print);
            _printRegistered = true;
        }

        private void InstallModuleLoaderHooks()
        {
            if (_moduleLoaderHooksInstalled)
            {
                return;
            }

            LuaDllExtension.RegisterCallback(L, "__zlua_load_module", s_loadModule);

            // 5.1: package.loaders + loadstring; 5.2+: package.searchers + load(string).
            const string installSearcherChunk = @"
local function zlua_module_searcher(modname)
    local src = __zlua_load_module(modname)
    if src == nil then
        return nil
    end
    local name = '@' .. modname:gsub('%.', '/') .. '.lua'
    local chunk, err = (loadstring or load)(src, name)
    if not chunk then
        error(err, 2)
    end
    return chunk
end

local searchers = package.searchers or package.loaders
table.insert(searchers, 2, zlua_module_searcher)
";
            DoStringIgnoreResult(installSearcherChunk);
            _moduleLoaderHooksInstalled = true;
        }

        [MonoLuaCallback(typeof(LuaCSFunction))]
        private static int Print(IntPtr luaState)
        {
            try
            {
                // Preserve the original Lua error object; the native gate throws only
                // after this managed reverse-P/Invoke frame has returned.
                return LuaPrintBuffer.TryEnqueueFromLuaPrint(luaState) ? 0 : LuaCallbackGate.ErrorSentinel;
            }
            catch (Exception ex)
            {
                return LuaCallbackBoundary.ToLuaError(luaState, ex);
            }
        }

        [MonoLuaCallback(typeof(LuaCSFunction))]
        private static int LoadModule(IntPtr luaState)
        {
            try
            {
                LuaEnv env = s_activeEnv;
                if (env == null || env._moduleLoader == null)
                {
                    LuaDll.lua_pushnil(luaState);
                    return 1;
                }

                string moduleName = LuaDllExtension.tostring(luaState, 1);
                if (string.IsNullOrWhiteSpace(moduleName))
                {
                    LuaDll.lua_pushnil(luaState);
                    return 1;
                }

                object loaded = env._moduleLoader(moduleName);
                if (loaded == null)
                {
                    LuaDll.lua_pushnil(luaState);
                    return 1;
                }

                if (loaded is string source)
                {
                    if (string.IsNullOrEmpty(source))
                    {
                        LuaDll.lua_pushnil(luaState);
                        return 1;
                    }

                    LuaDll.lua_pushstring(luaState, source);
                    return 1;
                }

                if (loaded is byte[] bytes)
                {
                    if (bytes.Length == 0)
                    {
                        LuaDll.lua_pushnil(luaState);
                        return 1;
                    }

                    LuaDll.lua_pushstring(luaState, Encoding.UTF8.GetString(bytes));
                    return 1;
                }

                LuaCallbackBoundary.Throw(
                    $"moduleLoader returned unsupported type '{loaded.GetType().FullName}' for '{moduleName}'");
                return 0;
            }
            catch (Exception ex)
            {
                return LuaCallbackBoundary.ToLuaError(luaState, ex);
            }
        }

        private void EnsureNotDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(LuaEnv));
            }
        }
    }
}
