namespace Rowles.LeanCorpus.Configuration.Settings;

/// <summary>Bindable HNSW query defaults. Unset values keep the baseline.</summary>
public sealed class LeanCorpusHnswSearchSettings
{
    /// <summary>Gets or sets the candidate list size while searching.</summary>
    public int? Ef { get; set; }

    /// <summary>Gets or sets how many times a filtered vector search widens its candidates.</summary>
    public int? MaxPostFilterRetries { get; set; }
}
