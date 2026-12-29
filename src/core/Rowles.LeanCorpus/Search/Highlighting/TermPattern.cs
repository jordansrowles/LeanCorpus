using Rowles.LeanCorpus.Codecs.Fst;

namespace Rowles.LeanCorpus.Search.Highlighting;

/// <summary>A query that stands for every term it matches: a prefix, a wildcard pattern or a misspelt word.</summary>
internal readonly record struct TermPattern(Query Query)
{
    /// <summary>Whether a query stands for terms by a pattern that a highlighter can test.</summary>
    internal static bool IsPattern(Query query) => query is PrefixQuery or WildcardQuery or FuzzyQuery;

    /// <summary>Whether the query finds this term.</summary>
    internal bool Matches(ReadOnlySpan<char> term) => Query switch
    {
        PrefixQuery prefix => term.StartsWith(prefix.Prefix, StringComparison.Ordinal),
        WildcardQuery wildcard => WildcardPattern.Matches(term, wildcard.Pattern),
        FuzzyQuery fuzzy => Math.Abs(term.Length - fuzzy.Term.Length) <= 2 * fuzzy.MaxEdits
            && LevenshteinDistance.ComputeBounded(fuzzy.Term, term, fuzzy.MaxEdits) <= fuzzy.MaxEdits,
        _ => false,
    };

    /// <summary>Whether any of the queries finds this term.</summary>
    internal static bool AnyMatches(IReadOnlyList<TermPattern> patterns, ReadOnlySpan<char> term)
    {
        for (int i = 0; i < patterns.Count; i++)
        {
            if (patterns[i].Matches(term))
                return true;
        }

        return false;
    }
}
