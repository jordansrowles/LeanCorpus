namespace Rowles.LeanCorpus.Configuration.Settings;

/// <summary>Bindable HNSW graph build settings. Unset values keep the baseline.</summary>
public sealed class LeanCorpusHnswBuildSettings
{
    /// <summary>Gets or sets the number of neighbours per node on upper layers.</summary>
    public int? M { get; set; }

    /// <summary>Gets or sets the candidate list size while building.</summary>
    public int? EfConstruction { get; set; }

    /// <summary>Gets or sets the number of neighbours per node on the base layer.</summary>
    public int? M0 { get; set; }
}
