namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>How one document is stored in the latest commit. Long values are truncated to the configured length.</summary>
/// <param name="DocumentId">The server document identifier.</param>
/// <param name="InternalDocumentId">The engine document number in the inspected commit.</param>
/// <param name="SegmentId">The segment that holds the document.</param>
/// <param name="CommitGeneration">The inspected commit.</param>
/// <param name="StoredFields">Stored field values by engine field name.</param>
/// <param name="DocValues">Doc-values columns.</param>
/// <param name="VectorDimensions">The dimension of each stored vector field.</param>
/// <param name="IsTruncated">Whether any value was cut to the configured length.</param>
public sealed record DocumentInspectionResponse(
    string DocumentId,
    int InternalDocumentId,
    string SegmentId,
    long? CommitGeneration,
    IReadOnlyDictionary<string, IReadOnlyList<string>> StoredFields,
    IReadOnlyList<InspectedDocValue> DocValues,
    IReadOnlyDictionary<string, int> VectorDimensions,
    bool IsTruncated);
