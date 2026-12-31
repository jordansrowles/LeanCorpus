namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>The latest commit: its documents, segments, files and format health.</summary>
public sealed record CommitInspectionResponse(
    long? CommitGeneration,
    long? ContentToken,
    int DocumentCount,
    int LiveDocumentCount,
    int DeletedDocumentCount,
    int FileCount,
    long TotalSizeBytes,
    bool HasUnsupportedFutureFormat,
    bool HasOutdatedCodec,
    bool HasUnknownFormat,
    int OrphanFileCount,
    IReadOnlyList<InspectedSegment> Segments,
    IReadOnlyList<InspectedIssue> Issues);
