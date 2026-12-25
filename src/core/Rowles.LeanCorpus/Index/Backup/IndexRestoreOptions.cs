namespace Rowles.LeanCorpus.Index.Backup;

/// <summary>
/// Configures index restore operations.
/// </summary>
public sealed class IndexRestoreOptions
{
    /// <summary>
    /// Gets or sets whether an existing, non-empty target index directory may be replaced. The previous
    /// directory is moved aside and only deleted after the restored copy is published; if publication
    /// fails, restore attempts to put it back and persist the parent directory. If rollback also fails,
    /// the exception identifies the target and retired paths for manual recovery.
    /// </summary>
    public bool OverwriteTargetDirectory { get; set; }

    /// <summary>
    /// Gets or sets whether the restored index is checked before it replaces the target. Defaults to <c>true</c>.
    /// If the check finds an error, restore throws an <see cref="InvalidDataException"/> and leaves the target as it was.
    /// The exception's <see cref="Exception.Data"/> holds the <see cref="IndexCheckResult"/> under that type's name.
    /// Turn this off only to recover what is left of a damaged backup, into an empty directory.
    /// </summary>
    public bool ValidateAfterRestore { get; set; } = true;

    /// <summary>Gets or sets whether commit statistics are restored when present in the manifest. Defaults to <c>true</c>.</summary>
    public bool RestoreCommitStats { get; set; } = true;
}
