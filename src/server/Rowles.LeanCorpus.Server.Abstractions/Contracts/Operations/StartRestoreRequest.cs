namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>Starts creating a new index from a backup, with the schema and settings the backup recorded.</summary>
/// <param name="BackupName">The backup to restore; an incremental backup brings its parents with it.</param>
/// <param name="IndexName">The new index's name; it must not exist.</param>
public sealed record StartRestoreRequest(string BackupName, string IndexName);
