using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Rowles.NativeABI.Generator.Model;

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
            s.Fields.Add((TypeMapper.Identifier(f.Name), c, f.Name, offset, size));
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
        if (parts.Length < 5 || parts[0] != "struct") return "invalid struct lock";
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
    public string Flaw() => Fields.Count == 0 || Fields.Any(f => !TypeMapper.Valid(f.Name)) ||
        Fields.GroupBy(f => f.Name).Any(g => g.Count() > 1) ? "missing, invalid or duplicate C fields"
        : !Sized ? null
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
            + string.Concat(Fields.Select(f => "if ((byte*)&value.@" + f.Managed + " - start != " + f.Offset + ") bad += \"" + Name + "." + f.Name + " \" + ((byte*)&value.@" + f.Managed + " - start) + \"; \"; ")) + "}\n";
    }
}
