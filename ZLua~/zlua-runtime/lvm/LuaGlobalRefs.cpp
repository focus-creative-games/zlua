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

#include "LuaGlobalRefs.h"

#include "LuaEnv.h"
#include "LuaLoader.h"

#include "../utils/LuaException.h"
#include "../utils/LuaStackGuard.h"
#include "../utils/LuaUtil.h"

#include <string>
#include <unordered_map>

namespace zlua
{
static std::unordered_map<std::string, int> s_ModuleRefs;
static std::unordered_map<std::string, int> s_ModuleFunctionRefs;

void LuaGlobalRefs::Clear()
{
    lua_State* L = LuaEnv::GetState();
    if (L != nullptr)
    {
        for (auto& kv : s_ModuleFunctionRefs)
        {
            luaL_unref(L, LUA_REGISTRYINDEX, kv.second);
        }

        for (auto& kv : s_ModuleRefs)
        {
            luaL_unref(L, LUA_REGISTRYINDEX, kv.second);
        }
    }

    s_ModuleFunctionRefs.clear();
    s_ModuleRefs.clear();
}

int LuaGlobalRefs::GetModuleRef(const char* moduleName)
{
    auto it = s_ModuleRefs.find(moduleName);
    if (it != s_ModuleRefs.end())
    {
        return it->second;
    }

    if (LuaLoader::GetModuleLoader() == nullptr)
    {
        LuaException::Throw("Lua module loader is not configured");
    }

    lua_State* L = LuaEnv::GetState();
    LuaStackGuard stackGuard(L);
    // Stack: [errhandler, require, moduleName] — errfunc so failures include Lua traceback.
    const int errFunc = LuaEnv::PushErrorHandler();
    if (lua_getglobal(L, "require") != LUA_TFUNCTION)
    {
        LuaException::Throw("Lua global 'require' is not available.");
    }

    lua_pushstring(L, moduleName);
    if (ProtectedLuaCall(L, 1, 1, errFunc) != LUA_OK)
    {
        std::string msg = std::string("Error requiring lua module '") + moduleName + "': " + LuaUtil::FormatErrorObject(L, -1);
        LuaException::Throw(msg.c_str());
    }

    lua_remove(L, errFunc);

    if (!lua_istable(L, -1))
    {
        std::string msg = std::string("Lua module '") + moduleName + "' must return a table.";
        LuaException::Throw(msg.c_str());
    }

    const int moduleRef = luaL_ref(L, LUA_REGISTRYINDEX);
    s_ModuleRefs[moduleName] = moduleRef;
    return moduleRef;
}

static int LookupModuleField(lua_State* L)
{
    // The key is argument 2. Keep any __index call inside ProtectedLuaCall.
    lua_gettable(L, 1);
    return 1;
}

int LuaGlobalRefs::FindModuleFunctionRef(const char* moduleName, const char* methodName)
{
    const int moduleRef = GetModuleRef(moduleName);
    lua_State* L = LuaEnv::GetState();
    LuaStackGuard stackGuard(L);

    const int errFunc = LuaEnv::PushErrorHandler();
    lua_pushcfunction(L, LookupModuleField);
    lua_rawgeti(L, LUA_REGISTRYINDEX, moduleRef);
    lua_pushstring(L, methodName);
    if (ProtectedLuaCall(L, 2, 1, errFunc) != LUA_OK)
    {
        std::string msg = std::string("Error resolving Lua function '") + moduleName + "." + methodName + "': " + LuaUtil::FormatErrorObject(L, -1);
        LuaException::Throw(msg.c_str());
    }
    if (!lua_isfunction(L, -1))
    {
        std::string msg = std::string("Lua function '") + moduleName + "." + methodName + "' not found.";
        LuaException::Throw(msg.c_str());
    }

    return luaL_ref(L, LUA_REGISTRYINDEX);
}

int LuaGlobalRefs::GetOrCreateModuleFunctionRef(const char* moduleName, const char* methodName)
{
    // Both inputs are C strings, so an embedded NUL marks the boundary unambiguously.
    std::string key(moduleName);
    key.push_back('\0');
    key.append(methodName);
    auto it = s_ModuleFunctionRefs.find(key);
    if (it != s_ModuleFunctionRefs.end())
        return it->second;

    const int functionRef = FindModuleFunctionRef(moduleName, methodName);
    s_ModuleFunctionRefs[key] = functionRef;
    return functionRef;
}
} // namespace zlua
