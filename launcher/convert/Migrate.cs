using System;
using System.Collections.Generic;
using System.Linq;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Forge.Convert
{
    /// Unity's player reads serialized objects with its own (built-in) layout: files from another patch release of the
    /// same line must be rewritten in the player's layout wherever a class changed (2020.3.1 -> 2020.3.48: Shader,
    /// PlayerSettings, BuildSettings, GraphicsSettings, ...). Fields are matched by name; new fields get their default
    /// (0 / false / empty); a new wrapper struct whose fields used to sit one level up is filled from there
    /// (2020.3.x moved a subprogram's parameters into m_Parameters).
    public sealed class Migrator
    {
        readonly ClassDatabaseFile srcDb, dstDb;
        readonly Dictionary<int, AssetTypeTemplateField> dstTemplates = new Dictionary<int, AssetTypeTemplateField>();
        readonly Dictionary<int, bool> differs = new Dictionary<int, bool>();
        public readonly string SrcVersion, DstVersion;

        public Migrator(AssetsManager am, string srcVersion, string dstVersion)
        {
            SrcVersion = srcVersion;
            DstVersion = dstVersion;
            dstDb = am.LoadClassDatabaseFromPackage(dstVersion);
            srcDb = am.LoadClassDatabaseFromPackage(srcVersion);   // last loaded = the one GetBaseField reads with
        }

        public bool Same => SrcVersion == DstVersion;

        static string Flat(AssetTypeTemplateField t)
        {
            var sb = new System.Text.StringBuilder();
            void W(AssetTypeTemplateField f)
            {
                sb.Append(f.Type).Append(' ').Append(f.Name).Append(f.IsAligned ? "A{" : "{");
                foreach (var c in f.Children) W(c);
                sb.Append('}');
            }
            W(t);
            return sb.ToString();
        }

        AssetTypeTemplateField Template(ClassDatabaseFile db, int id)
        {
            var c = db.FindAssetClassByID(id);
            if (c == null) return null;
            var t = new AssetTypeTemplateField();
            t.FromClassDatabase(db, c, false);
            return t;
        }

        /// Whether objects of this class must be rewritten for the player. MonoBehaviour (script data the class database
        /// doesn't describe) is never rewritten.
        public bool Differs(int typeId)
        {
            if (Same || typeId == (int)AssetClassID.MonoBehaviour || typeId < 0) return false;
            if (differs.TryGetValue(typeId, out bool d)) return d;
            var s = Template(srcDb, typeId);
            var t = Template(dstDb, typeId);
            d = s != null && t != null && Flat(s) != Flat(t);
            differs[typeId] = d;
            if (d) dstTemplates[typeId] = t;
            return d;
        }

        public byte[] ToPlayerLayout(int typeId, AssetTypeValueField src)
        {
            var dst = ValueBuilder.DefaultValueFieldFromTemplate(dstTemplates[typeId]);
            CopyInto(src, dst);
            if (typeId == (int)AssetClassID.BuildSettings && At.Has(dst, "m_Version")) At.SetStr(dst["m_Version"], DstVersion);
            // 2021.2.x moved a material's keywords from one space-separated string (m_ShaderKeywords) to a list
            // (m_ValidKeywords); matched by name they'd be lost (no alpha test, normal maps, emission, ...).
            if (typeId == (int)AssetClassID.Material && At.Has(src, "m_ShaderKeywords") && At.Has(dst, "m_ValidKeywords") &&
                At.Items(dst["m_ValidKeywords"]).Count == 0)
            {
                var kw = (src["m_ShaderKeywords"].AsString ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var vec = dst["m_ValidKeywords"];
                var items = new List<AssetTypeValueField>();
                foreach (var k in kw.Distinct()) { var it = At.NewItem(vec); At.SetStr(it, k); items.Add(it); }
                At.SetItems(vec, items);
            }
            return dst.WriteToByteArray(false);
        }

        static bool IsNum(AssetValueType v) => v >= AssetValueType.Bool && v <= AssetValueType.Double;

        static void CopyInto(AssetTypeValueField src, AssetTypeValueField dst)
        {
            var tf = dst.TemplateField;
            if (tf.IsArray)
            {
                if (tf.ValueType == AssetValueType.ByteArray)
                {
                    var b = src.Value != null && src.Value.ValueType == AssetValueType.ByteArray ? src.AsByteArray : new byte[0];
                    dst.Value = new AssetTypeValue(AssetValueType.ByteArray, b);
                    return;
                }
                var elemT = tf.Children.Count > 1 ? tf.Children[1] : null;
                var kids = new List<AssetTypeValueField>();
                if (elemT != null && src.Children != null)
                    foreach (var sc in src.Children)
                    {
                        var dc = ValueBuilder.DefaultValueFieldFromTemplate(elemT);
                        CopyInto(sc, dc);
                        kids.Add(dc);
                    }
                dst.Children = kids;
                dst.Value = new AssetTypeValue(AssetValueType.Array, new AssetTypeArrayInfo(kids.Count));
                return;
            }
            var vt = tf.ValueType;
            if (vt == AssetValueType.String)
            {
                if (src.Value != null) dst.Value = new AssetTypeValue(src.AsString ?? "");
                return;
            }
            if (IsNum(vt))
            {
                if (src.Value == null || !IsNum(src.Value.ValueType)) return;
                if (vt == AssetValueType.Float) dst.Value = new AssetTypeValue(src.Value.ValueType == AssetValueType.Float || src.Value.ValueType == AssetValueType.Double ? src.AsFloat : (float)At.Num(src));
                else if (vt == AssetValueType.Double) dst.Value = new AssetTypeValue(src.Value.ValueType == AssetValueType.Float || src.Value.ValueType == AssetValueType.Double ? src.AsDouble : (double)At.Num(src));
                else At.SetNum(dst, src.Value.ValueType == AssetValueType.Float || src.Value.ValueType == AssetValueType.Double ? (long)src.AsDouble : At.Num(src));
                return;
            }
            if (dst.Children == null) return;
            foreach (var dc in dst.Children)
            {
                var sc = src.Get(dc.FieldName);
                if (sc != null && !sc.IsDummy) { CopyInto(sc, dc); continue; }
                // new wrapper struct around fields the source has directly
                if (!dc.TemplateField.IsArray && dc.Children != null && dc.Children.Count > 0 &&
                    dc.Children.Any(g => { var x = src.Get(g.FieldName); return x != null && !x.IsDummy; }))
                    CopyInto(src, dc);
            }
        }
    }
}
