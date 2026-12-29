using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;

namespace Rowles.LeanCorpus.Search.Highlighting;

/// <summary>
/// Extracts text snippets from stored fields with matching terms highlighted.
/// Query term occurrences are located directly in the text via case-insensitive
/// substring search with word-boundary validation, avoiding the cost of full
/// re-analysis through the standard analyser pipeline. One instance can be used by several threads.
/// </summary>
/// <remarks><inheritdoc cref="IHighlighter" path="/remarks"/></remarks>
public sealed class Highlighter : IHighlighter
{
    private readonly string _preTag;
    private readonly string _postTag;
    private readonly StopWordFilter _stopWordFilter;

    /// <summary>Initialises a new <see cref="Highlighter"/> with the given tags.</summary>
    /// <param name="preTag">Opening highlight tag, e.g. "&lt;b&gt;" or "&lt;em&gt;".</param>
    /// <param name="postTag">Closing highlight tag, e.g. "&lt;/b&gt;" or "&lt;/em&gt;".</param>
    /// <param name="analyser">
    /// Retained for binary compatibility; no longer used. Highlighting now locates
    /// query terms directly in the stored text without re-analysing.
    /// </param>
    public Highlighter(string preTag = "<b>", string postTag = "</b>", IAnalyser? analyser = null)
    {
        _ = analyser; // retained for binary compatibility, no longer consumed
        _preTag = preTag;
        _postTag = postTag;
        _stopWordFilter = new StopWordFilter(null);
    }

    /// <summary>
    /// Returns the best snippet from <paramref name="text"/> containing highlighted
    /// occurrences of the query terms. Returns the original text (truncated) if no matches.
    /// </summary>
    /// <param name="text">The stored field text to highlight.</param>
    /// <param name="queryTerms">Terms to highlight. Stop words are ignored.</param>
    /// <param name="maxSnippetLength">Maximum number of characters taken from the text. Tags and ellipses are added to them.</param>
    /// <returns>A snippet of <paramref name="text"/> with matching terms wrapped in highlight tags, with ellipsis when truncated.</returns>
    public string GetBestFragment(string text, IReadOnlySet<string> queryTerms, int maxSnippetLength = 200)
        => GetBestFragment(text, queryTerms, [], maxSnippetLength);

    /// <summary>Highlights the given terms, and every word that one of the patterns stands for.</summary>
    internal string GetBestFragment(string text, IReadOnlySet<string> queryTerms, IReadOnlyList<TermPattern> patterns, int maxSnippetLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxSnippetLength);
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        // Scan for each query term directly in the text at word boundaries.
        var matches = new List<(int Start, int End)>();
        foreach (var term in queryTerms)
        {
            if (!string.IsNullOrEmpty(term) && !_stopWordFilter.IsStopWord(term.AsSpan()))
                FindTermOccurrences(text, term, matches);
        }

        if (patterns.Count > 0)
            FindPatternOccurrences(text, patterns, matches);
        if (matches.Count == 0)
            return Snippet.Truncate(text, maxSnippetLength);

        // Of two matches at the same place, the longest is marked.
        matches.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        return Snippet.Build(text, matches, Snippet.FindWindow(text, matches, maxSnippetLength), _preTag, _postTag);
    }

    /// <inheritdoc />
    public string GetBestFragment(string text, Query query,
        IReadOnlyList<TermVectorEntry>? termVectors = null,
        int maxSnippetLength = 200)
    {
        var (terms, patterns) = ExtractTermsAndPatterns(query);
        return GetBestFragment(text, terms, patterns, maxSnippetLength);
    }

    /// <summary>Extracts query terms from a query for use with GetBestFragment.</summary>
    /// <param name="query">The query from which to collect searchable terms.</param>
    /// <returns>A case-insensitive set of term strings suitable for use with one of the GetBestFragment overloads.</returns>
    /// <remarks>
    /// A prefix, wildcard or fuzzy query gives its own text and not the terms it finds. Pass the query itself to
    /// GetBestFragment to have those highlighted.
    /// </remarks>
    public static HashSet<string> ExtractTerms(Query query)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectTerms(query, terms, patterns: null);
        return terms;
    }

    /// <summary>Extracts the terms of a query, and apart from them the queries that stand for several terms.</summary>
    internal static (HashSet<string> Terms, List<TermPattern> Patterns) ExtractTermsAndPatterns(Query query)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var patterns = new List<TermPattern>();
        CollectTerms(query, terms, patterns);
        return (terms, patterns);
    }

    private static void CollectTerms(Query query, HashSet<string> terms, List<TermPattern>? patterns)
    {
        switch (query)
        {
            case PrefixQuery or WildcardQuery or FuzzyQuery when patterns is not null:
                patterns.Add(new TermPattern(query));
                break;
            case TermQuery tq:
                terms.Add(tq.Term);
                break;
            case BooleanQuery bq:
                foreach (var clause in bq.Clauses)
                    if (clause.Occur != Occur.MustNot)
                        CollectTerms(clause.Query, terms, patterns);
                break;
            case PhraseQuery pq:
                foreach (var t in pq.Terms)
                    terms.Add(t);
                break;
            case MultiPhraseQuery mpq:
                foreach (var group in mpq.TermGroups)
                    foreach (var t in group)
                        terms.Add(t);
                break;
            case PrefixQuery prefixQ:
                terms.Add(prefixQ.Prefix);
                break;
            case WildcardQuery wq:
                terms.Add(wq.Pattern);
                break;
            case FuzzyQuery fq:
                terms.Add(fq.Term);
                break;
            case TermInSetQuery tisq:
                foreach (var t in tisq.Terms)
                    terms.Add(t);
                break;
            case SynonymQuery synonymQuery:
                foreach (var term in synonymQuery.Terms)
                    terms.Add(term);
                break;
            case CombinedFieldsQuery cfq:
                foreach (var t in cfq.Terms)
                    terms.Add(t);
                break;
            case ConstantScoreQuery csq:
                CollectTerms(csq.Inner, terms, patterns);
                break;
            case DisjunctionMaxQuery dmq:
                foreach (var disjunct in dmq.Disjuncts)
                    CollectTerms(disjunct, terms, patterns);
                break;
            case FunctionScoreQuery fsq:
                CollectTerms(fsq.Inner, terms, patterns);
                break;
            // Range, vector, regex, span, interval, point-set, match-all/none, and
            // field-exists queries have no directly extractable text terms — skip silently.
        }
    }

    /// <summary>
    /// Finds all occurrences of <paramref name="term"/> in <paramref name="text"/>
    /// that sit at word boundaries (preceded and followed by a non-letter-or-digit
    /// character, or the start/end of the string).
    /// </summary>
    private static void FindTermOccurrences(string text, string term, List<(int Start, int End)> results)
    {
        int searchStart = 0;
        while (searchStart < text.Length)
        {
            int idx = text.IndexOf(term, searchStart, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                break;

            bool leftBoundary = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            bool rightBoundary = idx + term.Length >= text.Length
                || !char.IsLetterOrDigit(text[idx + term.Length]);

            if (leftBoundary && rightBoundary)
                results.Add((idx, idx + term.Length));

            searchStart = idx + 1;
        }
    }

    /// <summary>Finds the words that a pattern stands for. Terms are usually in lower case, so words are tried that way too.</summary>
    private void FindPatternOccurrences(string text, IReadOnlyList<TermPattern> patterns, List<(int Start, int End)> results)
    {
        for (int start = 0, end; start < text.Length; start = end + 1)
        {
            end = start;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || char.IsSurrogate(text[end])))
                end++;
            if (end == start)
                continue;

            var word = text.AsSpan(start, end - start);
            if (!_stopWordFilter.IsStopWord(word)
                && (TermPattern.AnyMatches(patterns, word) || TermPattern.AnyMatches(patterns, word.ToString().ToLowerInvariant())))
                results.Add((start, end));
        }
    }
}
