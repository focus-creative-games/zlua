using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using dnlib.DotNet;
using ZLua.CppCodeGen;

namespace ZLua.Utils
{
    /// <summary>
    /// Internal bridge identity, independent of user-visible Lua/XML names.
    /// N + UTF-8 length-prefixed assembly and definition name; G/S/A/P/R encode type constructors.
    /// Keep in sync with MetadataUtil::AppendBridgeTypeIdentity.
    /// </summary>
    public static class BridgeIdentity
    {
        private static readonly Dictionary<string, string> SymbolKeys = new Dictionary<string, string>(StringComparer.Ordinal);

        public static void BeginGeneration()
        {
            SymbolKeys.Clear();
        }

        public static string Atom(string value)
        {
            return Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture) + ":" + value;
        }

        public static string Definition(TypeDef type)
        {
            if (type.Module?.Assembly == null)
            {
                throw new CodeGenException("Bridge type has no defining assembly: " + type.FullName);
            }
            return "N" + Atom(type.Module.Assembly.Name.String) + Atom(type.FullName.Replace('/', '+'));
        }

        public static string Type(TypeSig signature)
        {
            TypeSig type = signature.RemovePinnedAndModifiers();
            switch (type.ElementType)
            {
            case ElementType.ByRef:
                return "R" + Type(type.Next);
            case ElementType.Ptr:
                return "P" + Type(type.Next);
            case ElementType.SZArray:
                return "S" + Type(type.Next);
            case ElementType.Array:
                return "A" + ((ArraySig)type).Rank.ToString(CultureInfo.InvariantCulture) + ":" + Type(type.Next);
            case ElementType.GenericInst:
            {
                var generic = (GenericInstSig)type;
                var result = new StringBuilder("G");
                result.Append(Definition(generic.GenericType.TypeDefOrRef.ResolveTypeDefThrow())).Append('<');
                foreach (TypeSig argument in generic.GenericArguments)
                    result.Append(Type(argument));
                return result.Append('>').ToString();
            }
            case ElementType.FnPtr:
                // IL2CPP metadata erases function-pointer signatures; only pointer passthrough is supported.
                return "F";
            case ElementType.Var:
            case ElementType.MVar:
                throw new CodeGenException("Unsupported bridge type identity: " + type);
            default:
                return Definition(type.ToTypeDefOrRef().ResolveTypeDefThrow());
            }
        }

        public static string Symbol(string kind, string key)
        {
            string identity = Atom(kind) + Atom(key);
            string symbol = kind + "_" + NameUtil.ToMd5Upper(identity);
            if (SymbolKeys.TryGetValue(symbol, out string existing) && existing != identity)
                throw new CodeGenException("Bridge symbol collision: " + symbol + " between " + existing + " and " + identity);
            SymbolKeys[symbol] = identity;
            return symbol;
        }

        public static string CppLiteral(string value)
        {
            var result = new StringBuilder("\"");
            // Octal byte escapes also avoid source/execution character-set differences on MSVC.
            foreach (byte b in Encoding.UTF8.GetBytes(value))
            {
                if (b >= 32 && b < 127 && b != '"' && b != '\\')
                    result.Append((char)b);
                else
                    result.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
            }
            return result.Append('"').ToString();
        }
    }
}
