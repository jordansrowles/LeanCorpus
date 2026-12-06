namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>One segment of the inspected commit.</summary>
public sealed record InspectedSegment(
    string SegmentId,
    int? DocumentCount,
    int? LiveDocumentCount,
    int? CommitGeneration,
    int? DeleteGeneration,
    long SizeBytes,
    bool? IsCompound,
    IReadOnlyList<InspectedFile> Files,
    IReadOnlyList<string> Warnings);
