using Rowles.NativeABI.Contracts;

namespace Rowles.NativeABI.Tool;

public static class ManifestFile
{
    public static string Select(string source, string version, params string[] selectors)
    {
        var manifest = Manifest.Parse(source);
        var entries = manifest.Entries.Values.Where(e => e.Kind is "adapter" or "projection").ToArray();
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        foreach (var selector in selectors)
        {
            var matches = entries.Where(e => selector == "--all" || e.Symbol == selector ||
                selector.EndsWith('*') && e.Symbol.StartsWith(selector[..^1], StringComparison.Ordinal)).ToArray();
            if (matches.Length == 0) throw new InvalidDataException("No public operation matches " + selector);
            foreach (var match in matches) symbols.Add(match.Symbol);
        }
        return manifest.Select(version, symbols).Text;
    }

    public static ContractChange[] Compare(string previous, string candidate)
    {
        var before = Manifest.Parse(previous);
        var after = Manifest.Parse(candidate);
        var changes = new List<ContractChange>();
        if (before.Prefix != after.Prefix) changes.Add(new("prefix", "breaking", before.Prefix, after.Prefix));
        foreach (var (name, old) in before.Entries)
        {
            if (!after.Entries.TryGetValue(name, out var current))
            {
                changes.Add(new(name, "breaking", old.Native, ""));
                continue;
            }
            if (old.Native != current.Native)
                changes.Add(new(name, Classify(old, current), old.Native, current.Native));
            if (old.Binding != current.Binding)
                changes.Add(new(name, "binding", old.Binding, current.Binding));
        }
        foreach (var (name, entry) in after.Entries)
            if (!before.Entries.ContainsKey(name)) changes.Add(new(name, "added", "", entry.Native));
        return changes.ToArray();
    }

    private static string Classify(ContractEntry before, ContractEntry after)
    {
        if (before.Kind != after.Kind || !before.Dependencies.SequenceEqual(after.Dependencies)) return "breaking";
        var old = before.Signature.Split(' ');
        var current = after.Signature.Split(' ');
        if (before.Kind == "enum" && current.Length > old.Length && old.Take(2).SequenceEqual(current.Take(2)) &&
            old.Skip(2).All(current.Skip(2).Contains)) return "enum-review";
        if (before.Kind == "struct" && old.Length >= 5 && current.Length > old.Length &&
            old[1] == "sized" && current[1] == "sized" && old[3] == current[3] &&
            old.Skip(4).SequenceEqual(current[4..old.Length]) &&
            old[2].StartsWith("size=", StringComparison.Ordinal) && current[2].StartsWith("size=", StringComparison.Ordinal) &&
            int.TryParse(old[2].AsSpan(5), out int size) && int.TryParse(current[2].AsSpan(5), out int next) && next > size &&
            int.TryParse(current[old.Length].Split('@').Last(), out int offset) && offset >= size)
            return "layout-review";
        return "breaking";
    }

    public static void Create(string path, string text)
    {
        Manifest.Parse(text);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream);
        writer.Write(text);
    }
}
