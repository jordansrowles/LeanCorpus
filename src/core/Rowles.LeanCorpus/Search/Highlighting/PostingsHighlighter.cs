using Rowles.LeanCorpus.Codecs.TermVectors;

namespace Rowles.LeanCorpus.Search.Highlighting;

/// <summary>
/// Extracts highlighted text snippets using term vector offsets from the index.
/// Unlike <see cref="Highlighter"/>, this does not re-analyse the stored text;
/// it uses pre-computed start/end character offsets from term vectors to locate
/// query terms in the original field text.
/// </summary>
/// <remarks><inheritdoc cref="IHighlighter" path="/remarks"/></remarks>
public sealed class PostingsHighlighter : IHighlighter
{
    private readonly string _preTag;
    private readonly string _postTag;

    /// <summary>Initialises a new <see cref="PostingsHighlighter"/> with the given highlight tags.</summary>
    /// <param name="preTag">Opening highlight tag, e.g. "&lt;b&gt;" or "&lt;em&gt;".</param>
    /// <param name="postTag">Closing highlight tag, e.g. "&lt;/b&gt;" or "&lt;/em&gt;".</param>
    public PostingsHighlighter(string preTag = "<b>", string postTag = "</b>")
    {
        _preTag = preTag;
        _postTag = postTag;
    }

    /// <summary>
    /// Returns the best snippet from <paramref name="text"/> containing highlighted
    /// occurrences of the query terms, using term vector offsets to locate terms.
    /// </summary>
    /// <param name="text">The stored field text to highlight.</param>
    /// <param name="termVectors">Term vector entries for the document and field, containing start/end offsets.</param>
    /// <param name="queryTerms">Lowercased terms to highlight.</param>
    /// <param name="maxSnippetLength">Maximum number of characters taken from the text. Tags and ellipses are added to them.</param>
    /// <returns>A snippet of <paramref name="text"/> with matching terms wrapped in highlight tags.</returns>
    public string GetBestFragment(string text, IReadOnlyList<TermVectorEntry> termVectors,
        IReadOnlySet<string> queryTerms, int maxSnippetLength = 200)
        => GetBestFragment(text, termVectors, queryTerms, [], maxSnippetLength);

    private string GetBestFragment(string text, IReadOnlyList<TermVectorEntry> termVectors,
        IReadOnlySet<string> queryTerms, List<TermPattern> patterns, int maxSnippetLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxSnippetLength);
        if (string.IsNullOrEmpty(text) || (queryTerms.Count == 0 && patterns.Count == 0) || termVectors.Count == 0)
            return Snippet.Truncate(text, maxSnippetLength);

        // Collect all matching (startOffset, endOffset) pairs from term vectors.
        var matchingOffsets = new List<(int Start, int End)>();
        if (TermVectorValues.Find(text, termVectors) is not var (first, last))
            return Snippet.Truncate(text, maxSnippetLength);
        foreach (var entry in termVectors)
        {
            if (!queryTerms.Contains(entry.Term) && !TermPattern.AnyMatches(patterns, entry.Term)) continue;
            if (entry.StartOffsets is null || entry.EndOffsets is null) continue;
            if (entry.StartOffsets.Length != entry.EndOffsets.Length) continue;

            for (int p = 0; p < entry.StartOffsets.Length; p++)
            {
                if (entry.Positions?.Length == entry.StartOffsets.Length && (entry.Positions[p] < first || entry.Positions[p] > last))
                    continue;
                int start = entry.StartOffsets[p];
                int end = entry.EndOffsets[p];
                if (start >= 0 && end > start && end <= text.Length)
                    matchingOffsets.Add((start, end));
            }
        }

        if (matchingOffsets.Count == 0)
            return Snippet.Truncate(text, maxSnippetLength);

        // Sort by start offset.
        matchingOffsets.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        return Snippet.Build(text, matchingOffsets, Snippet.FindWindow(text, matchingOffsets, maxSnippetLength), _preTag, _postTag);
    }

    /// <inheritdoc />
    public string GetBestFragment(string text, Query query,
        IReadOnlyList<TermVectorEntry>? termVectors = null,
        int maxSnippetLength = 200)
    {
        var (terms, patterns) = Highlighter.ExtractTermsAndPatterns(query);
        return GetBestFragment(text, termVectors ?? [], terms, patterns, maxSnippetLength);
    }
}
