namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>One backup in the server's backup root.</summary>
/// <param name="Name">The backup name.</param>
/// <param name="IndexName">The index the backup was taken from.</param>
/// <param name="ParentBackupName">The backup this one builds on, for an incremental backup.</param>
/// <param name="CommitGeneration">The commit the backup holds.</param>
/// <param name="CreatedUtc">When the backup was taken.</param>
/// <param name="FileCount">The files the backup's commit needs, including inherited ones.</param>
public sealed record BackupSummary(string Name, string IndexName, string? ParentBackupName, long CommitGeneration, DateTimeOffset CreatedUtc, int FileCount);
