namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>The result of a backup operation.</summary>
/// <param name="Backup">The new backup.</param>
/// <param name="CopiedFileCount">Files copied; the rest were inherited from the parent backup.</param>
public sealed record BackupResult(BackupSummary Backup, int CopiedFileCount);
