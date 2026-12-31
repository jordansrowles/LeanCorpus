namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches values between two bounds, interpreted by the field's type.</summary>
/// <remarks>
/// Bounds are strings so that one contract serves every field type: integers for Int64 fields, invariant-culture
/// numbers for Double fields, date-times in the field's date format for DateTime fields, addresses for IP fields and
/// terms for keyword fields. A missing bound is open.
/// </remarks>
/// <param name="Field">The indexed field.</param>
/// <param name="From">The lower bound, or <see langword="null"/> for none.</param>
/// <param name="To">The upper bound, or <see langword="null"/> for none.</param>
/// <param name="IncludeFrom">Whether the lower bound itself matches.</param>
/// <param name="IncludeTo">Whether the upper bound itself matches.</param>
public sealed record RangeQueryDefinition(
    string Field,
    string? From = null,
    string? To = null,
    bool IncludeFrom = true,
    bool IncludeTo = true) : QueryDefinition;
