namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>A page of postings from the latest commit.</summary>
/// <param name="Field">The inspected field.</param>
/// <param name="Term">The inspected term.</param>
/// <param name="CommitGeneration">The commit the postings were read from.</param>
/// <param name="Postings">The postings in document order.</param>
/// <param name="NextAfterDocument">The cursor for the next page, or <see langword="null"/> after the last posting.</param>
public sealed record PostingsInspectionResponse(string Field, string Term, long? CommitGeneration, IReadOnlyList<InspectedPosting> Postings, int? NextAfterDocument);
