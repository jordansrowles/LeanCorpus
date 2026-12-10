namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>Lists the indexed terms of one field in ordinal order.</summary>
/// <param name="Field">A text, keyword or boolean field, or <c>_id</c>.</param>
/// <param name="Prefix">Only terms that start with this text.</param>
/// <param name="After">Only terms after this one; the previous page's <c>NextAfter</c>.</param>
/// <param name="Limit">The most terms to return.</param>
public sealed record TermsInspectionRequest(string Field, string? Prefix = null, string? After = null, int Limit = 100);
