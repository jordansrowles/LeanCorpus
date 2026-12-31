
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.DependencyInjection.Internal;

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
        string path = LeanCorpusIndexPaths.ResolveLinks(definition.CanonicalPath);
        foreach (LeanCorpusIndexDefinition existing in _definitions.Values)
        {
            if (LeanCorpusIndexPaths.Comparer.Equals(LeanCorpusIndexPaths.ResolveLinks(existing.CanonicalPath), path))
                throw new ArgumentException($"The LeanCorpus indexes '{existing.Name}' and '{definition.Name}' use the same directory '{path}'.", nameof(definition));
        }

        _definitions.Add(definition.Name, definition);
        return this;
    }

    /// <summary>The lexicons to register with the engine, by language. A later one replaces an earlier one.</summary>
    internal Dictionary<string, LanguageLexicon> Lexicons { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, LeanCorpusIndexDefinition> Snapshot() => new(_definitions, StringComparer.Ordinal);
}
