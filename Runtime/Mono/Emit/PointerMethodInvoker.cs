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
using System.Reflection;
using System.Reflection.Emit;
using ZLua.Marshaling;

namespace ZLua.Emit
{
    /// <summary>
    /// Mono <see cref="MethodInfo.Invoke"/> / Expression cannot marshal pointer signatures; emit IL stubs.
    /// </summary>
    internal static class PointerMethodInvoker
    {
        private static readonly Dictionary<MethodInfo, Func<object, object[], object>> s_invokers =
            new Dictionary<MethodInfo, Func<object, object[], object>>();

        private static readonly MethodInfo PointerArgToNativeIntMethod =
            typeof(PointerMethodInvoker).GetMethod(nameof(PointerArgToNativeInt), BindingFlags.NonPublic | BindingFlags.Static);

        private static readonly MethodInfo BoxNativePointerReturnMethod =
            typeof(PointerMethodInvoker).GetMethod(nameof(BoxNativePointerReturn), BindingFlags.NonPublic | BindingFlags.Static);

        internal static object Invoke(MethodInfo method, object target, object[] args)
        {
            Func<object, object[], object> invoker;
            lock (s_invokers)
            {
                if (!s_invokers.TryGetValue(method, out invoker))
                {
                    invoker = CreateInvoker(method);
                    s_invokers[method] = invoker;
                }
            }

            return invoker(target, args);
        }

        private static long PointerArgToNativeInt(object value)
        {
            return PointerMarshal.CoerceToAddress(value).ToInt64();
        }

        private static object BoxNativePointerReturn(long nativeAddress)
        {
            if (nativeAddress == 0)
            {
                return null;
            }

            return new IntPtr(nativeAddress);
        }

        private static Func<object, object[], object> CreateInvoker(MethodInfo method)
        {
            DynamicMethod dynamicMethod = new DynamicMethod(
                $"zlua_ptr_invoke_{method.DeclaringType?.Name}_{method.Name}",
                typeof(object),
                new[] { typeof(object), typeof(object[]) },
                true);

            ILGenerator il = dynamicMethod.GetILGenerator();
            ParameterInfo[] parameters = method.GetParameters();

            if (!method.IsStatic)
            {
                EmitLoadTarget(il, method.DeclaringType);
            }

            for (int i = 0; i < parameters.Length; i++)
            {
                EmitLoadArgumentFromObjectArray(il, parameters[i].ParameterType, i);
            }

            if (method.IsStatic || method.DeclaringType.IsValueType)
            {
                il.Emit(OpCodes.Call, method);
            }
            else
            {
                il.Emit(OpCodes.Callvirt, method);
            }
            EmitBoxReturnValue(il, method.ReturnType);
            il.Emit(OpCodes.Ret);

            return (Func<object, object[], object>)dynamicMethod.CreateDelegate(typeof(Func<object, object[], object>));
        }

        private static void EmitLoadTarget(ILGenerator il, Type declaringType)
        {
            il.Emit(OpCodes.Ldarg_0);
            if (declaringType.IsValueType)
            {
                // Managed pointer into the box — mutate in place (no copy / WriteBack).
                il.Emit(OpCodes.Unbox, declaringType);
            }
            else
            {
                il.Emit(OpCodes.Castclass, declaringType);
            }
        }

        private static void EmitLoadArgumentFromObjectArray(ILGenerator il, Type parameterType, int index)
        {
            // unbox.any Nullable<T> accepts both null and boxed T and preserves the call signature.
            if (parameterType.IsByRef)
            {
                throw new NotSupportedException($"pointer invoke does not support by-ref parameter {parameterType.FullName}");
            }

            if (PointerMarshal.IsPointerLikeType(parameterType))
            {
                EmitLoadObjectArrayElement(il, index);
                il.Emit(OpCodes.Call, PointerArgToNativeIntMethod);
                il.Emit(OpCodes.Conv_I);
                return;
            }

            if (parameterType.IsEnum)
            {
                EmitLoadObjectArrayElement(il, index);
                il.Emit(OpCodes.Unbox_Any, parameterType);
                return;
            }

            if (parameterType.IsValueType)
            {
                EmitLoadObjectArrayElement(il, index);
                il.Emit(OpCodes.Unbox_Any, parameterType);
                return;
            }

            EmitLoadReferenceArgument(il, parameterType, index);
        }

        private static void EmitLoadObjectArrayElement(ILGenerator il, int index)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem_Ref);
        }

        private static void EmitLoadReferenceArgument(ILGenerator il, Type referenceType, int index)
        {
            Label hasValue = il.DefineLabel();
            Label done = il.DefineLabel();

            EmitLoadObjectArrayElement(il, index);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brtrue_S, hasValue);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Br_S, done);
            il.MarkLabel(hasValue);
            il.Emit(OpCodes.Castclass, referenceType);
            il.MarkLabel(done);
        }

        private static void EmitBoxReturnValue(ILGenerator il, Type returnType)
        {
            if (returnType == typeof(void))
            {
                il.Emit(OpCodes.Ldnull);
                return;
            }

            if (PointerMarshal.IsPointerLikeType(returnType))
            {
                if (IntPtr.Size == 8)
                {
                    il.Emit(OpCodes.Conv_I8);
                }
                else
                {
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Conv_I8);
                }

                il.Emit(OpCodes.Call, BoxNativePointerReturnMethod);
                return;
            }

            if (returnType.IsEnum)
            {
                il.Emit(OpCodes.Box, Enum.GetUnderlyingType(returnType));
                return;
            }

            if (returnType.IsValueType)
            {
                il.Emit(OpCodes.Box, returnType);
                return;
            }

            il.Emit(OpCodes.Castclass, typeof(object));
        }
    }
}
