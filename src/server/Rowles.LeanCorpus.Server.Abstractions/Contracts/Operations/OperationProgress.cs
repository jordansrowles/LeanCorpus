namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>How far an operation has got.</summary>
/// <param name="Completed">Units done so far: documents for reindex, otherwise steps.</param>
/// <param name="Total">The expected units, when known.</param>
/// <param name="Stage">What the operation is doing now.</param>
public sealed record OperationProgress(long Completed, long? Total, string? Stage);
