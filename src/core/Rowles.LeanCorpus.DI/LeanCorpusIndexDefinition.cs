using Rowles.LeanCorpus.DependencyInjection.Internal;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.DependencyInjection;

/// <summary>Describes one local index: where it lives, how it opens and how its engine is configured.</summary>
/// <remarks>Do not change a definition after it has been registered or passed to a factory.</remarks>
public sealed class LeanCorpusIndexDefinition
{
    private readonly List<Action<IndexWriterConfig>> _writer = [];
    private readonly List<Action<SearcherManagerConfig>> _searchers = [];
    private Tuple<string, string>? _resolvedPath;

    /// <summary>Creates a definition for the index called <paramref name="name"/>.</summary>
    /// <param name="name">The local index name, unique within one provider.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public LeanCorpusIndexDefinition(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
    }

    /// <summary>Gets the local index name.</summary>
    public string Name { get; }

    /// <summary>
    /// Gets or sets the index directory. Required. A relative path is relative to the current directory at the time the
    /// definition is registered or first passed to a factory, and stays there when the current directory changes later.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>Gets or sets whether the index opens with a writer. The default is <see cref="LeanCorpusIndexOpenMode.ReadWrite"/>.</summary>
    public LeanCorpusIndexOpenMode Mode { get; set; } = LeanCorpusIndexOpenMode.ReadWrite;

    /// <summary>
    /// Gets or sets whether opening may create the index. The default is <see cref="LeanCorpusIndexCreation.OpenExisting"/>:
    /// looking an index up never creates one.
    /// </summary>
    public LeanCorpusIndexCreation Creation { get; set; } = LeanCorpusIndexCreation.OpenExisting;

    /// <summary>
    /// Gets or sets the engine settings for this index. When <see langword="null"/>, configurations are created from the
    /// process-wide <see cref="LeanCorpusDefaults"/> at open time.
    /// </summary>
    public LeanCorpusConfigurationProfile? Profile { get; set; }

    /// <summary>Adds a change applied to the writer configuration after it is created from <see cref="Profile"/>.</summary>
    /// <param name="configure">Changes the writer configuration.</param>
    /// <returns>This definition.</returns>
    public LeanCorpusIndexDefinition ConfigureWriter(Action<IndexWriterConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _writer.Add(configure);
        return this;
    }

    /// <summary>Adds a change applied to the searcher manager configuration after it is created from <see cref="Profile"/>.</summary>
    /// <param name="configure">Changes the searcher manager configuration.</param>
    /// <returns>This definition.</returns>
    public LeanCorpusIndexDefinition ConfigureSearchers(Action<SearcherManagerConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _searchers.Add(configure);
        return this;
    }

    /// <summary>Validates the definition.</summary>
    /// <exception cref="ArgumentException">The path is missing, or the mode or creation is not valid.</exception>
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Path))
            throw new ArgumentException($"The LeanCorpus index '{Name}' has no path.", nameof(Path));
        if (!Enum.IsDefined(Mode))
            throw new ArgumentException($"The LeanCorpus index '{Name}' has an undefined open mode.", nameof(Mode));
        if (!Enum.IsDefined(Creation))
            throw new ArgumentException($"The LeanCorpus index '{Name}' has an undefined creation mode.", nameof(Creation));
        if (Mode == LeanCorpusIndexOpenMode.ReadOnly && Creation == LeanCorpusIndexCreation.CreateNew)
            throw new ArgumentException($"The LeanCorpus index '{Name}' is read-only and cannot be created.", nameof(Creation));
    }

    /// <summary>Gets the canonical directory path used to detect two definitions for one directory, fixed at its first use.</summary>
    internal string CanonicalPath
    {
        get
        {
            string path = Path!;
            if (_resolvedPath is not { } resolved || !string.Equals(resolved.Item1, path, StringComparison.Ordinal))
                _resolvedPath = resolved = Tuple.Create(path, LeanCorpusIndexPaths.Canonicalise(path));
            return resolved.Item2;
        }
    }

    /// <summary>Creates fresh open options; nothing created here is shared with another open.</summary>
    internal LeanCorpusIndexOpenOptions CreateOpenOptions()
    {
        LeanCorpusConfigurationProfile profile = Profile ?? LeanCorpusConfigurationProfile.CaptureProcessDefaults();
        IndexWriterConfig? writer = null;
        if (Mode == LeanCorpusIndexOpenMode.ReadWrite)
        {
            writer = profile.CreateWriterConfig();
            foreach (Action<IndexWriterConfig> configure in _writer)
                configure(writer);
            writer.Validate();
        }
        SearcherManagerConfig searchers = profile.CreateSearcherManagerConfig();
        foreach (Action<SearcherManagerConfig> configure in _searchers)
            configure(searchers);
        searchers.Validate();
        return new LeanCorpusIndexOpenOptions { Mode = Mode, Creation = Creation, WriterConfig = writer, SearcherConfig = searchers };
    }
}
