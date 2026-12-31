using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Rowles.NativeABI.Contracts;

internal sealed class Manifest
{
    internal const string Marker = "NativeABI\t";
    internal readonly string Prefix;
    internal readonly Version Abi;
    internal readonly SortedDictionary<string, ContractEntry> Entries = new SortedDictionary<string, ContractEntry>(StringComparer.Ordinal);

    internal Manifest(string prefix, string version, IEnumerable<ContractEntry> entries)
    {
        if (!Version.TryParse(version, out var abi) || abi.Build < 0 || abi.Revision >= 0 || abi.ToString() != version ||
            !Token(prefix))
            throw new InvalidDataException("Expected a prefix and major.minor.patch.");
        Prefix = prefix;
        Abi = abi;
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!Token(entry.Symbol) || Entries.ContainsKey(entry.Symbol) || !identities.Add(entry.Identity))
                throw new InvalidDataException("Invalid or duplicate contract entry " + entry.Symbol);
            Entries.Add(entry.Symbol, entry);
        }
        foreach (var entry in Entries.Values)
            foreach (var dependency in entry.Dependencies)
                if (!Entries.ContainsKey(dependency))
                    throw new InvalidDataException(entry.Symbol + " requires " + dependency);
    }

    private static bool Token(string text) => text.Length > 0 && text.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or '-');

    internal string Text => Marker + "1\t" + Prefix + "\t" + Abi + "\tcdecl64\n" + string.Concat(Entries.Values.Select(e => e.Row));
    internal string NativeHash => Hash("cdecl64\t" + Prefix + "\n" + string.Concat(Entries.Values.Select(e => e.Native)));
    internal string BindingHash => Hash(string.Concat(Entries.Values.Select(e => e.Binding)));

    private static string Hash(string value)
    {
        using var algorithm = SHA256.Create();
        return BitConverter.ToString(algorithm.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
    }

    internal static Manifest Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var header = lines[0].Split('\t');
        if (header.Length != 5 || header[0] != "NativeABI" || header[1] != "1" || header[4] != "cdecl64")
            throw new InvalidDataException("Expected NativeABI manifest format 1 for 64-bit cdecl.");
        var entries = new List<ContractEntry>();
        foreach (var line in lines.Skip(1).Where(l => l.Length != 0))
        {
            var fields = line.Split('\t');
            if (fields.Length != 6 || fields.Take(5).Any(string.IsNullOrWhiteSpace) ||
                fields[3] is not ("runtime" or "adapter" or "projection" or "enum" or "struct" or "handle"))
                throw new InvalidDataException("Malformed manifest entry " + fields[0]);
            entries.Add(new ContractEntry(fields[0], fields[1], fields[2], fields[3], fields[4],
                fields[5] == "-" ? Array.Empty<string>() : fields[5].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)));
        }
        var manifest = new Manifest(header[2], header[3], entries);
        if (!manifest.Entries.TryGetValue(manifest.Prefix + "_abi_version", out var version) || version.Kind != "runtime" ||
            manifest.Text != text.Replace("\r\n", "\n"))
            throw new InvalidDataException("Incomplete or non-canonical manifest.");
        return manifest;
    }

    internal static string RuntimeHandle(string prefix, string symbol)
    {
        if (symbol.StartsWith(prefix + "_list_", StringComparison.Ordinal)) return prefix + "_list";
        if (symbol.StartsWith(prefix + "_cancel_", StringComparison.Ordinal)) return prefix + "_cancel";
        return "";
    }

    internal Manifest Select(string version, IEnumerable<string> symbols)
    {
        var pending = new Stack<string>(symbols.Concat(Entries.Values.Where(e => e.Kind == "runtime" && RuntimeHandle(Prefix, e.Symbol).Length == 0).Select(e => e.Symbol)));
        var selected = new HashSet<string>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var name = pending.Pop();
            if (!Entries.TryGetValue(name, out var entry)) throw new InvalidDataException("Unknown symbol " + name);
            if (selected.Add(name))
                foreach (var dependency in entry.Dependencies) pending.Push(dependency);
        }
        return new Manifest(Prefix, version, selected.Select(name => Entries[name]));
    }
}
