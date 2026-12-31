namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>Starts a force merge.</summary>
/// <param name="IndexName">The index to merge.</param>
/// <param name="MaxSegments">The segment budget, at least 1.</param>
public sealed record StartForceMergeRequest(string IndexName, int MaxSegments = 1);
