using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.TermVectors;

namespace Rowles.LeanCorpus.Search.Highlighting;

/// <summary>
/// Cascading highlighter that selects the best strategy based on available data.
/// </summary>
/// <remarks>
/// <para>
/// When term vectors with character offsets are available, delegates to
/// <see cref="TermVectorHighlighter"/> for phrase-aware, boundary-scanned
/// highlighting without re-analysis.
/// </para>
/// <para>
/// Otherwise falls back to <see cref="Highlighter"/>, which analyses the stored text
/// when an analyser is given, and looks for the query terms in it as they are when not.
/// </para>
/// <inheritdoc cref="IHighlighter" path="/remarks"/>
/// </remarks>
public sealed class HybridHighlighter : IHighlighter
{
    private readonly TermVectorHighlighter _termVectorHighlighter;
    private readonly Highlighter _highlighter;

    /// <summary>
    /// Initialises a new <see cref="HybridHighlighter"/> with the given highlight
    /// tags.
    /// </summary>
    /// <param name="preTag">Opening highlight tag, e.g. "&lt;b&gt;" or "&lt;em&gt;".</param>
    /// <param name="postTag">Closing highlight tag, e.g. "&lt;/b&gt;" or "&lt;/em&gt;".</param>
    /// <param name="fallbackAnalyser">
    /// The analyser of the field, for texts without term vector offsets, or
    /// <see langword="null"/> for none. See <see cref="Highlighter"/>.
    /// </param>
    public HybridHighlighter(string preTag = "<b>", string postTag = "</b>",
        IAnalyser? fallbackAnalyser = null)
    {
        _termVectorHighlighter = new TermVectorHighlighter(preTag, postTag, fallbackAnalyser);
        _highlighter = new Highlighter(preTag, postTag, fallbackAnalyser);
    }

    /// <inheritdoc />
    public string GetBestFragment(string text, Query query,
        IReadOnlyList<TermVectorEntry>? termVectors = null,
        int maxSnippetLength = 200)
    {
        if (termVectors is { Count: > 0 } && HasOffsets(termVectors))
            return _termVectorHighlighter.GetBestFragment(text, query, termVectors, maxSnippetLength);
        return _highlighter.GetBestFragment(text, query, termVectors, maxSnippetLength);
    }

    private static bool HasOffsets(IReadOnlyList<TermVectorEntry> tvs)
    {
        foreach (var tv in tvs)
            if (tv.StartOffsets is not null && tv.EndOffsets is not null)
                return true;
        return false;
    }
}
