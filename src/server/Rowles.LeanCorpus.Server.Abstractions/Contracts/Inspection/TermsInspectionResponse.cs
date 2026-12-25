namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>A page of indexed terms from the latest commit.</summary>
/// <param name="Field">The inspected field.</param>
/// <param name="CommitGeneration">The commit the terms were read from.</param>
/// <param name="Terms">The terms in ordinal order.</param>
/// <param name="NextAfter">The cursor for the next page, or <see langword="null"/> after the last term.</param>
public sealed record TermsInspectionResponse(string Field, long? CommitGeneration, IReadOnlyList<InspectedTerm> Terms, string? NextAfter);
