using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.Index;

/// <summary>Whether a <see cref="LeanCorpusIndexHandle"/> owns a writer.</summary>
public enum LeanCorpusIndexOpenMode
{
    /// <summary>Opens a writer and searchers. Only one writer can own an index directory at a time.</summary>
    ReadWrite,

    /// <summary>Opens searchers only. No writer is created and no storage is ever created.</summary>
    ReadOnly,
}

/// <summary>Whether opening a <see cref="LeanCorpusIndexHandle"/> may create a new index.</summary>
public enum LeanCorpusIndexCreation
{
    /// <summary>The directory must already contain a committed index.</summary>
    OpenExisting,

    /// <summary>The directory must not contain a committed index. The handle creates one with an initial empty commit.</summary>
    CreateNew,

    /// <summary>Opens a committed index, or creates one when the directory has no commit.</summary>
    OpenOrCreate,

    /// <summary>
    /// The directory must already exist. A directory without a commit opens as an empty index and opening writes
    /// nothing; a writer writes the first commit when it commits. Use this for a copy that receives its first commit
    /// later, such as a read-only replica.
    /// </summary>
    OpenDirectory,
}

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
