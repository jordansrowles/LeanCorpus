namespace Rowles.LeanCorpus.DependencyInjection;

/// <summary>The indexes registered with <see cref="LeanCorpusServiceCollectionExtensions.AddLeanCorpus"/>.</summary>
public sealed class LeanCorpusIndexCollection
{
    private readonly Dictionary<string, LeanCorpusIndexDefinition> _definitions = new(StringComparer.Ordinal);

    internal LeanCorpusIndexCollection()
    {
    }

    /// <summary>Gets the registered index names.</summary>
    public IReadOnlyCollection<string> Names => _definitions.Keys;

    /// <summary>Registers an index.</summary>
    /// <param name="name">The index name, unique within the collection.</param>
    /// <param name="configure">Sets the index path and options.</param>
    /// <returns>This collection.</returns>
    /// <exception cref="ArgumentException">
    /// The name is already registered, the definition is not valid, or another registered index uses the same directory.
    /// </exception>
    public LeanCorpusIndexCollection Add(string name, Action<LeanCorpusIndexDefinition> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var definition = new LeanCorpusIndexDefinition(name);
        configure(definition);
        Add(definition);
        return this;
    }

    /// <summary>Registers an index from a definition.</summary>
    /// <param name="definition">The definition. Do not change it afterwards.</param>
    /// <returns>This collection.</returns>
    /// <exception cref="ArgumentException">
    /// The name is already registered, the definition is not valid, or another registered index uses the same directory.
    /// </exception>
    public LeanCorpusIndexCollection Add(LeanCorpusIndexDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        definition.Validate();
        if (_definitions.ContainsKey(definition.Name))
            throw new ArgumentException($"A LeanCorpus index named '{definition.Name}' is already registered.", nameof(definition));
        string path = definition.CanonicalPath;
        foreach (LeanCorpusIndexDefinition existing in _definitions.Values)
        {
            if (LeanCorpusIndexPaths.Comparer.Equals(existing.CanonicalPath, path))
                throw new ArgumentException($"The LeanCorpus indexes '{existing.Name}' and '{definition.Name}' use the same directory '{path}'.", nameof(definition));
        }

        _definitions.Add(definition.Name, definition);
        return this;
    }

    internal Dictionary<string, LeanCorpusIndexDefinition> Snapshot() => new(_definitions, StringComparer.Ordinal);
}

/// <summary>Compares index directory paths the way the operating system usually does.</summary>
internal static class LeanCorpusIndexPaths
{
    /// <summary>Gets the comparer: case-insensitive on Windows and macOS, case-sensitive elsewhere.</summary>
    internal static StringComparer Comparer { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>Returns the full path without a trailing separator.</summary>
    internal static string Canonicalise(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
