namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>One document that contains a term.</summary>
/// <param name="InternalDocumentId">The engine document number in the inspected commit.</param>
/// <param name="DocumentId">The server document identifier.</param>
/// <param name="SegmentId">The segment that holds the document.</param>
/// <param name="Frequency">How often the term occurs in the document's field.</param>
/// <param name="Positions">The term positions, when requested and indexed.</param>
public sealed record InspectedPosting(int InternalDocumentId, string? DocumentId, string SegmentId, int Frequency, IReadOnlyList<int>? Positions);
