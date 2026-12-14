using System.Globalization;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed record SearchSpec(
    SearchKind Kind,
    string? Value = null,
    double Min = 0,
    double Max = 0,
    bool IncludeMin = true,
    bool IncludeMax = true)
{
    public static IReadOnlyList<SearchSpec> Cases { get; } =
    [
        new(SearchKind.MatchAll),
        new(SearchKind.Category, "alpha"),
        new(SearchKind.Category, "beta"),
        new(SearchKind.Category, "updated"),
        new(SearchKind.BodyTerm, "alpha"),
        new(SearchKind.BodyTerm, "beta"),
        new(SearchKind.BodyTerm, "replacement"),
        new(SearchKind.BodyTerm, "missing"),
        new(SearchKind.PriceRange, Min: 0, Max: 100),
        new(SearchKind.PriceRange, Min: 20, Max: 70, IncludeMin: true, IncludeMax: false),
        new(SearchKind.PriceRange, Min: 50, Max: 50),
        new(SearchKind.PriceRange, Min: 101, Max: 120)
    ];

    public Query ToQuery() => Kind switch
    {
        SearchKind.MatchAll => new MatchAllDocsQuery(),
        SearchKind.Category => new TermQuery("category", Value!),
        SearchKind.BodyTerm => new TermQuery("body", Value!),
        SearchKind.PriceRange => new RangeQuery("price", Min, Max, IncludeMin, IncludeMax),
        _ => throw new ArgumentOutOfRangeException(nameof(Kind), Kind, "Unknown search kind.")
    };

    public bool Matches(ModelDocument document) => Kind switch
    {
        SearchKind.MatchAll => true,
        SearchKind.Category => string.Equals(document.Category, Value, StringComparison.Ordinal),
        SearchKind.BodyTerm => document.Body.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(Value!, StringComparer.Ordinal),
        SearchKind.PriceRange =>
            (IncludeMin ? document.Price >= Min : document.Price > Min) &&
            (IncludeMax ? document.Price <= Max : document.Price < Max),
        _ => throw new ArgumentOutOfRangeException(nameof(Kind), Kind, "Unknown search kind.")
    };

    public override string ToString() => Kind switch
    {
        SearchKind.MatchAll => "MatchAll",
        SearchKind.Category => $"Category={Value}",
        SearchKind.BodyTerm => $"BodyTerm={Value}",
        SearchKind.PriceRange => $"PriceRange={(IncludeMin ? '[' : '(')}" +
            $"{Min.ToString(CultureInfo.InvariantCulture)}..{Max.ToString(CultureInfo.InvariantCulture)}" +
            $"{(IncludeMax ? ']' : ')')}",
        _ => Kind.ToString()
    };
}
