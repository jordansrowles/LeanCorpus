using Rowles.LeanCorpus.Codecs.CodecKit;

namespace Rowles.LeanCorpus.Index;

/// <summary>
/// Options controlling index validation depth.
/// </summary>
public sealed class IndexCheckOptions
{
    /// <summary>Initialises validation options and captures the current codec catalogue default.</summary>
    public IndexCheckOptions()
        : this(LeanCorpusDefaults.GetSnapshot())
    {
    }

    internal IndexCheckOptions(LeanCorpusDefaultSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Catalog = snapshot.Codecs.Catalog.IsSet ? snapshot.Codecs.Catalog.Value : CodecCatalog.Default;
    }

    /// <summary>Gets or sets the immutable codec catalogue used for frame and temporary-file validation.</summary>
    public CodecCatalog Catalog { get; set; } = CodecCatalog.Default;

    /// <summary>Gets or sets a value indicating whether all deep validation checks should run.</summary>
    public bool Deep { get; set; }

    /// <summary>Gets or sets a value indicating whether postings should be deeply validated.</summary>
    public bool VerifyPostings { get; set; }

    /// <summary>Gets or sets a value indicating whether stored fields should be deeply validated.</summary>
    public bool VerifyStoredFields { get; set; }

    /// <summary>Gets or sets a value indicating whether DocValues should be deeply validated.</summary>
    public bool VerifyDocValues { get; set; }

    /// <summary>Gets or sets a value indicating whether vector files should be deeply validated.</summary>
    public bool VerifyVectors { get; set; }

    /// <summary>Gets or sets a value indicating whether HNSW graph files should be deeply validated.</summary>
    public bool VerifyHnsw { get; set; }

    /// <summary>
    /// Has no extra effect. Every check already reads each live-doc file and compares its counts with the commit.
    /// </summary>
    public bool VerifyLiveDocs { get; set; }

    /// <summary>Gets or sets a value indicating whether optional sidecar files should be checked when present.</summary>
    public bool IncludeOptionalSidecars { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether index files that no readable commit uses should be reported, as
    /// <see cref="IndexCheckSeverity.Info"/> issues with code <see cref="IndexCheckIssueCodes.OrphanFile"/>.
    /// Default: <see langword="false"/>. While a writer is open, its uncommitted files are reported too.
    /// </summary>
    public bool IncludeOrphans { get; set; }
}
