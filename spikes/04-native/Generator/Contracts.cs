using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace NativeAbi.Generator
{
    /// <summary>
    /// The C side of an enum. C values belong to member names, not to the managed numbers: when the managed enum is
    /// renumbered, the C values stay as locked and the generated conversion translates.
    /// </summary>
    internal sealed class EnumContract
    {
        public string Name;
        public INamedTypeSymbol Type;
        public string CType, CsType;
        public bool Flags;
        public List<(string Name, decimal C, decimal Managed)> Members = new List<(string, decimal, decimal)>();
        public string Identity => Type.GetDocumentationCommentId();
        public string Signature => "enum " + CType + string.Concat(Members.Select(m => " " + m.Name + "=" + m.C.ToString(CultureInfo.InvariantCulture)));
        public bool Translated => Members.Any(m => m.C != m.Managed);

        public static EnumContract Create(string name, INamedTypeSymbol type, string cType, string csType, IEnumerable<(string, decimal)> extra, string locked, Action<string> broken, Action<string> gained, Action renumbered)
        {
            var contract = new EnumContract { Name = name, Type = type, CType = cType, CsType = csType, Flags = type.GetAttributes().Any(a => a.AttributeClass?.Name == "FlagsAttribute") };
            var managed = type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
                .Select(f => (Name: TypeMapper.Snake(f.Name).ToUpperInvariant(), Value: Convert.ToDecimal(f.ConstantValue, CultureInfo.InvariantCulture)))
                .Concat(extra.Select(x => (Name: x.Item1.ToUpperInvariant(), Value: x.Item2))).ToList();
            var pinned = new Dictionary<string, decimal>(StringComparer.Ordinal);
            if (locked != null)
            {
                var parts = locked.Split(' ');
                if (parts[1] != cType) broken("its type was " + parts[1] + " and is now " + cType);
                foreach (var p in parts.Skip(2)) { var at = p.LastIndexOf('='); pinned[p.Substring(0, at)] = decimal.Parse(p.Substring(at + 1), CultureInfo.InvariantCulture); }
                foreach (var gone in pinned.Keys.Where(k => managed.All(m => m.Name != k))) broken(gone + " no longer exists");
            }
            foreach (var m in managed)
            {
                if (!pinned.TryGetValue(m.Name, out var c))
                {
                    c = m.Value;
                    // A second name for an existing value follows it. Otherwise a taken number moves to the next free one.
                    var alias = managed.FirstOrDefault(o => o.Name != m.Name && o.Value == m.Value && pinned.ContainsKey(o.Name));
                    if (alias.Name != null) c = pinned[alias.Name];
                    else if (pinned.Values.Contains(c))
                    {
                        if (contract.Flags) broken(m.Name + " needs a bit that is already in use");
                        else c = pinned.Values.Max() + 1;
                    }
                    pinned[m.Name] = c;
                    if (locked != null) gained(m.Name + "=" + c.ToString(CultureInfo.InvariantCulture));
                }
                contract.Members.Add((m.Name, c, m.Value));
            }
            contract.Members = contract.Members.OrderBy(m => m.C).ThenBy(m => m.Name, StringComparer.Ordinal).ToList();
            if (contract.Translated) { if (contract.Flags) broken("flag values changed, which cannot be translated"); else renumbered(); }
            return contract;
        }

        public string Header() => "typedef " + CType + " " + Name + ";\nenum {\n" + string.Join(",\n", Members.Select(m => "    " + Name.ToUpperInvariant() + "_" + m.Name + " = " + m.C.ToString(CultureInfo.InvariantCulture))) + "\n};\n\n";

        public string Conversions()
        {
            var T = TypeMapper.Cs(Type);
            string N(decimal d) => d.ToString(CultureInfo.InvariantCulture);
            string Cast(decimal d) => "unchecked((" + CsType + ")(" + N(d) + "))";
            var sb = new StringBuilder("    public static " + T + " From_" + Name + "(" + CsType + " value) => ");
            var error = "throw new global::System.ArgumentOutOfRangeException(null, \"\" + value + \" is not a value of " + Name + ".\")";
            if (Flags)
            {
                ulong mask = 0;
                foreach (var m in Members) mask |= m.C < 0 ? unchecked((ulong)(long)m.C) : (ulong)m.C;
                sb.Append("(unchecked((ulong)value) & ~" + mask.ToString(CultureInfo.InvariantCulture) + "UL) == 0 ? (" + T + ")value : " + error + ";\n");
            }
            else
                sb.Append("value switch { " + string.Concat(Members.GroupBy(m => m.C).Select(g => N(g.Key) + " => (" + T + ")(" + N(g.First().Managed) + "), ")) + "_ => " + error + " };\n");
            sb.Append("    public static " + CsType + " To_" + Name + "(" + T + " value) => ");
            sb.Append(Translated && !Flags ? "(" + CsType + ")value switch { " + string.Concat(Members.GroupBy(m => m.Managed).Select(g => N(g.Key) + " => " + Cast(g.First().C) + ", ")) + "_ => (" + CsType + ")value };\n" : "(" + CsType + ")value;\n");
            return sb.ToString();
        }
    }

    /// <summary>The C layout of a struct that is copied by value.</summary>
    internal sealed class StructContract
    {
        public string Name;
        public INamedTypeSymbol Type;
        public bool Sized;
        public int Size, Align = 1, End;
        public List<(string Name, string CType, string Managed, int Offset, int Size)> Fields = new List<(string, string, string, int, int)>();
        public string Identity => "S:" + Name;
        public string Signature => "struct " + (Sized ? "sized" : "fixed") + " size=" + Size + " align=" + Align + string.Concat(Fields.Select(f => " " + f.Name + ":" + f.CType.Replace(" ", "~") + "@" + f.Offset));

        /// <summary>Natural alignment, which every 64-bit platform .NET supports shares between C and sequential structs.</summary>
        public static StructContract Create(string name, INamedTypeSymbol type, bool sized, TypeMapper mapper, Action<IFieldSymbol> unsupported)
        {
            var s = new StructContract { Name = name, Type = type, Sized = sized };
            foreach (var f in type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
            {
                int size; string c;
                if (f.Type is IPointerTypeSymbol p) { size = 8; c = p.PointedAtType.SpecialType == SpecialType.System_Byte ? "const char*" : "void*"; }
                else if (f.Type.SpecialType == SpecialType.System_UIntPtr) { size = 8; c = "size_t"; }
                // Booleans and enums are left out: a struct is copied as raw bytes, so nothing would check their values.
                else if (f.Type.TypeKind != TypeKind.Enum && f.Type.SpecialType != SpecialType.System_Boolean && mapper.TryPlain(f.Type, out c, out var cs))
                    size = cs == "byte" || cs == "sbyte" ? 1 : cs == "short" || cs == "ushort" ? 2 : cs == "long" || cs == "ulong" || cs == "double" || cs == "nint" ? 8 : 4;
                else { unsupported(f); continue; }
                var offset = (s.End + size - 1) / size * size;
                s.Align = Math.Max(s.Align, size);
                s.Fields.Add((TypeMapper.Snake(f.Name), c, f.Name, offset, size));
                s.End = offset + size;
            }
            s.Size = (s.End + s.Align - 1) / s.Align * s.Align;
            return s;
        }

        /// <summary>Compares with the locked layout. Fixed structs may not change; sized ones may only gain fields at the end.</summary>
        public string Break(string locked)
        {
            if (locked == Signature) return null;
            var parts = locked.Split(' ');
            if (parts[1] != (Sized ? "sized" : "fixed")) return "it was " + parts[1] + " and is now " + (Sized ? "sized" : "fixed");
            if (!Sized) return "a fixed struct may never change; add a new struct and function instead";
            var before = parts.Skip(4).ToList();
            var now = Signature.Split(' ').Skip(4).ToList();
            for (int i = 0; i < before.Count; i++)
                if (i >= now.Count || now[i] != before[i]) return "field '" + before[i] + "' moved, changed or was removed; only add fields at the end";
            return null;
        }

        /// <summary>
        /// A caller's struct_size covers hidden padding, so a field added there later would read the caller's garbage.
        /// </summary>
        public string Flaw() => !Sized ? null
            : Fields.Count == 0 || Fields[0].Name != "struct_size" || Fields[0].CType != "uint32_t" ? "its first field must be 'uint StructSize'"
            : Size != End ? "it ends with " + (Size - End) + " bytes of hidden padding; add a field to fill them" : null;

        public string Header(string assert, string summary)
        {
            var h = new StringBuilder(summary + "typedef struct " + Name + " {\n");
            foreach (var f in Fields) h.Append("    " + f.CType + " " + f.Name + ";\n");
            h.Append("} " + Name + ";\n#if UINTPTR_MAX == UINT64_MAX\n");
            foreach (var f in Fields) h.Append(assert + "(offsetof(" + Name + ", " + f.Name + ") == " + f.Offset + ", \"" + Name + "." + f.Name + " moved\");\n");
            return h.Append(assert + "(sizeof(" + Name + ") == " + Size + ", \"" + Name + " changed size\");\n#endif\n\n").ToString();
        }

        /// <summary>The same checks against the layout .NET really uses.</summary>
        public string Verify()
        {
            var t = TypeMapper.Cs(Type);
            return "        { " + t + " value = default; byte* start = (byte*)&value; if (sizeof(" + t + ") != " + Size + ") bad += \"" + Name + " size \" + sizeof(" + t + ") + \"; \"; "
                + string.Concat(Fields.Select(f => "if ((byte*)&value." + f.Managed + " - start != " + f.Offset + ") bad += \"" + Name + "." + f.Name + " \" + ((byte*)&value." + f.Managed + " - start) + \"; \"; ")) + "}\n";
        }
    }
}
