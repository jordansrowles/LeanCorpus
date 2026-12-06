namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>The result of a restore operation.</summary>
/// <param name="IndexName">The index the backup was restored into.</param>
/// <param name="CommitGeneration">The restored commit.</param>
/// <param name="RestoredFileCount">The files written.</param>
public sealed record RestoreResult(string IndexName, long CommitGeneration, int RestoredFileCount);
