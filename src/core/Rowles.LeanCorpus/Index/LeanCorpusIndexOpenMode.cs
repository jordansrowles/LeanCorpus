namespace Rowles.LeanCorpus.Index;

/// <summary>Whether a <see cref="LeanCorpusIndexHandle"/> owns a writer.</summary>
public enum LeanCorpusIndexOpenMode
{
    /// <summary>Opens a writer and searchers. Only one writer can own an index directory at a time.</summary>
    ReadWrite,

    /// <summary>Opens searchers only. No writer is created and no storage is ever created.</summary>
    ReadOnly,
}
