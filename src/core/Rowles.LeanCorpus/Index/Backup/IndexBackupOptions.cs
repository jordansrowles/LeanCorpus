namespace Rowles.LeanCorpus.Index.Backup;

/// <summary>
/// Configures index backup creation.
/// </summary>
public sealed class IndexBackupOptions
{
    /// <summary>Gets or sets the commit generation to back up. When <c>null</c>, the latest readable commit is used.</summary>
    public int? CommitGeneration { get; set; }

    /// <summary>
    /// Gets or sets whether a backup directory that is not empty may be replaced, with everything in it. The new backup is
    /// written inside it first and takes its place when complete, so there must be room for both.
    /// An incremental backup cannot replace a backup that it may depend on.
    /// </summary>
    public bool OverwriteBackupDirectory { get; set; }

    /// <summary>Gets or sets whether <c>stats_N.json</c> is included when present. Defaults to <c>true</c>.</summary>
    public bool IncludeCommitStats { get; set; } = true;

    /// <summary>
    /// Gets or sets the previous backup directory used to create a manifest-linked incremental backup.
    /// When <c>null</c>, all files are copied and the backup is self-contained.
    /// </summary>
    public string? PreviousBackupDirectoryPath { get; set; }
}
