using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using System.Globalization;

namespace Rowles.NativeABI.Generator.Model;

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
    public string Signature => (Flags ? "flags " : "enum ") + CType + string.Concat(Members.Select(m => " " + m.Name + "=" + m.C.ToString(CultureInfo.InvariantCulture)));
    public bool Translated => Members.Any(m => m.C != m.Managed);

    public static EnumContract Create(string name, INamedTypeSymbol type, string cType, string csType, IEnumerable<(string, decimal)> extra, string locked, Action<string> broken, Action<string> gained, Action renumbered)
    {
        var contract = new EnumContract { Name = name, Type = type, CType = cType, CsType = csType, Flags = type.GetAttributes().Any(a => a.AttributeClass?.Name == "FlagsAttribute") };
        var managed = type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
            .Select(f => (Name: TypeMapper.Snake(f.Name).ToUpperInvariant(), Value: Convert.ToDecimal(f.ConstantValue, CultureInfo.InvariantCulture)))
            .Concat(extra.Select(x => (Name: x.Item1.ToUpperInvariant(), Value: x.Item2))).ToList();
        if (managed.GroupBy(m => m.Name).Any(group => group.Count() > 1))
            broken("duplicate C enum member");
        (decimal min, decimal max) = csType switch
        {
            "byte" => (0m, (decimal)byte.MaxValue), "sbyte" => (sbyte.MinValue, sbyte.MaxValue),
            "ushort" => (0m, ushort.MaxValue), "short" => (short.MinValue, short.MaxValue),
            "uint" => (0m, uint.MaxValue), "int" => (int.MinValue, int.MaxValue),
            "ulong" => (0m, ulong.MaxValue), _ => (long.MinValue, long.MaxValue)
        };
        var pinned = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (locked != null)
        {
            var parts = locked.Split(' ');
            if (parts[0] != (contract.Flags ? "flags" : "enum")) broken("flags category changed");
            if (parts.Length < 2) { broken("incomplete enum lock"); return contract; }
            if (parts[1] != cType) broken("its type was " + parts[1] + " and is now " + cType);
            foreach (var part in parts.Skip(2))
            {
                int at = part.LastIndexOf('=');
                if (at < 1 || !decimal.TryParse(part.Substring(at + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                    || number < min || number > max || pinned.ContainsKey(part.Substring(0, at)))
                {
                    broken("invalid enum lock");
                    return contract;
                }
                pinned.Add(part.Substring(0, at), number);
            }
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
                    else
                    {
                        c = pinned.Values.Max() + 1;
                        if (c > max) c = min;
                        while (c <= max && pinned.Values.Contains(c)) c++;
                        if (c > max) { broken("no free enum value"); return contract; }
                    }
                }
                pinned[m.Name] = c;
                if (locked != null) gained(m.Name + "=" + c.ToString(CultureInfo.InvariantCulture));
            }
            contract.Members.Add((m.Name, c, m.Value));
        }
        if (contract.Members.GroupBy(m => m.C).Any(group => group.Select(m => m.Managed).Distinct().Count() > 1)
            || contract.Members.GroupBy(m => m.Managed).Any(group => group.Select(m => m.C).Distinct().Count() > 1))
            broken("enum aliases changed");
        contract.Members = contract.Members.OrderBy(m => m.C).ThenBy(m => m.Name, StringComparer.Ordinal).ToList();
        if (contract.Translated) { if (contract.Flags) broken("flag values changed, which cannot be translated"); else renumbered(); }
        return contract;
    }

    public string Header()
    {
        string Literal(decimal value) => value == long.MinValue ? "INT64_MIN"
            : value.ToString(CultureInfo.InvariantCulture) + (value > long.MaxValue ? "ULL" : "LL");
        return "typedef " + CType + " " + Name + ";\n" + string.Concat(Members.Select(m =>
            "#define " + Name.ToUpperInvariant() + "_" + m.Name + " ((" + Name + ")(" + Literal(m.C) + "))\n")) + "\n";
    }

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
        sb.Append(Translated && !Flags ? "(" + CsType + ")value switch { " + string.Concat(Members.GroupBy(m => m.Managed).Select(g => N(g.Key) + " => " + Cast(g.First().C) + ", ")) + "_ => " + error + " };\n" : "(" + CsType + ")value;\n");
        return sb.ToString();
    }
}
