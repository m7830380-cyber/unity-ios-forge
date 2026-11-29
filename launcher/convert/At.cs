using System;
using System.Collections.Generic;
using System.Linq;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Forge.Convert
{
    /// Small helpers over AssetsTools.NET value trees (vectors, numbers of any width, deep copies).
    public static class At
    {
        /// Elements of a vector / map field (the "Array" child's children).
        public static List<AssetTypeValueField> Items(AssetTypeValueField vec) => vec["Array"].Children;

        public static void SetItems(AssetTypeValueField vec, List<AssetTypeValueField> items)
        {
            var arr = vec["Array"];
            arr.Children = items;
            arr.Value = new AssetTypeValue(AssetValueType.Array, new AssetTypeArrayInfo(items.Count));
        }

        public static AssetTypeValueField NewItem(AssetTypeValueField vec) => ValueBuilder.DefaultValueFieldFromArrayTemplate(vec["Array"]);

        public static byte[] Bytes(AssetTypeValueField f)
        {
            if (f.Value != null && f.Value.ValueType == AssetValueType.ByteArray) return f.AsByteArray;
            return f["Array"].AsByteArray;
        }

        public static void SetBytes(AssetTypeValueField f, byte[] b)
        {
            var t = f.Value != null && f.Value.ValueType == AssetValueType.ByteArray ? f : f["Array"];
            t.Value = new AssetTypeValue(AssetValueType.ByteArray, b);
        }

        public static long Num(AssetTypeValueField f)
        {
            switch (f.TemplateField.ValueType)
            {
                case AssetValueType.Bool: return f.AsBool ? 1 : 0;
                case AssetValueType.Int8: return f.AsSByte;
                case AssetValueType.UInt8: return f.AsByte;
                case AssetValueType.Int16: return f.AsShort;
                case AssetValueType.UInt16: return f.AsUShort;
                case AssetValueType.Int32: return f.AsInt;
                case AssetValueType.UInt32: return f.AsUInt;
                case AssetValueType.Int64: return f.AsLong;
                case AssetValueType.UInt64: return (long)f.AsULong;
                default: throw new InvalidOperationException($"{f.FieldName}: not a number ({f.TemplateField.ValueType})");
            }
        }

        public static void SetNum(AssetTypeValueField f, long v)
        {
            AssetTypeValue nv;
            switch (f.TemplateField.ValueType)
            {
                case AssetValueType.Bool: nv = new AssetTypeValue(v != 0); break;
                case AssetValueType.Int8: nv = new AssetTypeValue((sbyte)v); break;
                case AssetValueType.UInt8: nv = new AssetTypeValue((byte)v); break;
                case AssetValueType.Int16: nv = new AssetTypeValue((short)v); break;
                case AssetValueType.UInt16: nv = new AssetTypeValue((ushort)v); break;
                case AssetValueType.Int32: nv = new AssetTypeValue((int)v); break;
                case AssetValueType.UInt32: nv = new AssetTypeValue((uint)v); break;
                case AssetValueType.Int64: nv = new AssetTypeValue(v); break;
                case AssetValueType.UInt64: nv = new AssetTypeValue((ulong)v); break;
                default: throw new InvalidOperationException($"{f.FieldName}: not a number ({f.TemplateField.ValueType})");
            }
            f.Value = nv;
        }

        public static void SetStr(AssetTypeValueField f, string s) => f.Value = new AssetTypeValue(s);

        /// Sets the child field `name` when it exists (fields differ slightly between Unity versions).
        public static bool TrySet(AssetTypeValueField parent, string name, long v)
        {
            var c = parent.Get(name);
            if (c == null || c.IsDummy) return false;
            SetNum(c, v);
            return true;
        }

        public static bool Has(AssetTypeValueField parent, string name)
        {
            var c = parent.Get(name);
            return c != null && !c.IsDummy;
        }

        public static AssetTypeValueField Clone(AssetTypeValueField f)
        {
            var n = new AssetTypeValueField();
            AssetTypeValue v = null;
            if (f.Value != null)
            {
                switch (f.Value.ValueType)
                {
                    case AssetValueType.Array: v = new AssetTypeValue(AssetValueType.Array, new AssetTypeArrayInfo(f.Value.AsArray.size)); break;
                    case AssetValueType.ByteArray: v = new AssetTypeValue(AssetValueType.ByteArray, (byte[])f.Value.AsByteArray.Clone()); break;
                    default: v = new AssetTypeValue(f.Value.ValueType, f.Value.AsObject); break;
                }
            }
            var kids = f.Children == null ? new List<AssetTypeValueField>() : f.Children.Select(Clone).ToList();
            n.Read(v, f.TemplateField, kids);
            return n;
        }

        /// The base field of a vector element template, filled with defaults (all zero / empty).
        public static AssetTypeValueField Default(AssetTypeTemplateField t) => ValueBuilder.DefaultValueFieldFromTemplate(t);
    }
}
