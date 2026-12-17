namespace Rowles.LeanCorpus.Index;

/// <summary>Health of a <see cref="LeanCorpusIndexHandle"/>.</summary>
public enum LeanCorpusIndexHealth
{
    /// <summary>The last commit and refresh succeeded.</summary>
    Healthy,

    /// <summary>A commit or refresh failed; earlier committed state stays searchable.</summary>
    Degraded,

    /// <summary>The writer or the handle failed and the index must be reopened.</summary>
    Faulted,
}
