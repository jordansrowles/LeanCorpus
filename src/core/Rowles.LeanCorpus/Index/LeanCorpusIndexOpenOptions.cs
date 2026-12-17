using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Index;

/// <summary>Options for <see cref="LeanCorpusIndexHandle.Open(string, LeanCorpusIndexOpenOptions?)"/>.</summary>
public sealed class LeanCorpusIndexOpenOptions
{
    /// <summary>Gets whether the handle owns a writer. The default is <see cref="LeanCorpusIndexOpenMode.ReadWrite"/>.</summary>
    public LeanCorpusIndexOpenMode Mode { get; init; } = LeanCorpusIndexOpenMode.ReadWrite;

    /// <summary>Gets whether opening may create an index. The default is <see cref="LeanCorpusIndexCreation.OpenExisting"/>.</summary>
    public LeanCorpusIndexCreation Creation { get; init; } = LeanCorpusIndexCreation.OpenExisting;

    /// <summary>
    /// Gets the writer configuration for <see cref="LeanCorpusIndexOpenMode.ReadWrite"/>. When <see langword="null"/>, a new
    /// <see cref="IndexWriterConfig"/> is created. The handle's writer owns the configuration; do not share one instance
    /// between handles.
    /// </summary>
    public IndexWriterConfig? WriterConfig { get; init; }

    /// <summary>Gets the searcher manager configuration. When <see langword="null"/>, a new configuration is created.</summary>
    public SearcherManagerConfig? SearcherConfig { get; init; }
}
