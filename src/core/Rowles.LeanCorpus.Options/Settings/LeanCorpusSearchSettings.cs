namespace Rowles.LeanCorpus.Configuration.Settings;

/// <summary>Bindable per-query defaults. Unset values keep the baseline.</summary>
public sealed class LeanCorpusSearchSettings
{
    /// <summary>Gets or sets the default limit on bytes a search may return.</summary>
    public long? MaxResultBytes { get; set; }

    /// <summary>Gets or sets the default time limit for a search.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>Gets or sets the HNSW query defaults.</summary>
    public LeanCorpusHnswSearchSettings Hnsw { get; set; } = new();

    internal void Apply(SearchDefaultOptions target)
    {
        target.MaxResultBytes = MaxResultBytes ?? target.MaxResultBytes;
        if (Timeout.HasValue)
            target.Timeout = Timeout;
        target.Hnsw.Ef = Hnsw.Ef ?? target.Hnsw.Ef;
        target.Hnsw.MaxPostFilterRetries = Hnsw.MaxPostFilterRetries ?? target.Hnsw.MaxPostFilterRetries;
    }
}
