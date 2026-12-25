namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>Engine statistics for every field of the latest commit.</summary>
public sealed record FieldStatisticsResponse(long? CommitGeneration, IReadOnlyList<InspectedField> Fields);
