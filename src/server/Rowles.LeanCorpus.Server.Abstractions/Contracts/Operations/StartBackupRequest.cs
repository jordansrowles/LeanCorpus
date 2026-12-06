namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>Starts a backup of an index's latest commit into the server's backup root.</summary>
/// <param name="IndexName">The index to back up. Pending writes are committed first.</param>
/// <param name="BackupName">The new backup's name: ASCII letters, digits, underscores and hyphens.</param>
/// <param name="ParentBackupName">An earlier backup of the same index; only files that changed since it are copied.</param>
public sealed record StartBackupRequest(string IndexName, string BackupName, string? ParentBackupName = null);
