namespace Rowles.LeanCorpus.Index.Backup;

/// <summary>
/// Configures index restore operations.
/// </summary>
public sealed class IndexRestoreOptions
{
    /// <summary>
    /// Gets or sets whether an existing, non-empty target index directory may be replaced. The previous
    /// directory is moved aside and only deleted after the restored copy is published; if publication
    /// fails, the previous directory is put back.
    /// </summary>
    public bool OverwriteTargetDirectory { get; set; }

    /// <summary>Gets or sets whether the restored index is validated after restore. Defaults to <c>true</c>.</summary>
    public bool ValidateAfterRestore { get; set; } = true;

    /// <summary>Gets or sets whether commit statistics are restored when present in the manifest. Defaults to <c>true</c>.</summary>
    public bool RestoreCommitStats { get; set; } = true;
}
