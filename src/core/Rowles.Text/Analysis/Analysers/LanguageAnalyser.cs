using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;

namespace Rowles.LeanCorpus.Analysis.Analysers;

/// <summary>
/// Configurable analyser that chains a tokeniser, lowercase normalisation,
/// stop-word removal, and optional stemming. Used by <see cref="AnalyserFactory"/>
/// for language-specific analysis pipelines.
/// </summary>
/// <remarks>
/// Concurrent owners obtain independent instances through
/// <see cref="IThreadLocalAnalyser.CreateThreadLocalAnalyser"/>.
/// </remarks>
public sealed class LanguageAnalyser : IThreadLocalAnalyser, ITermNormaliser, IAnalysisIdentityProvider
{
    private readonly Analyser _inner;

    /// <summary>
    /// Initialises a new <see cref="LanguageAnalyser"/> with the specified tokeniser, stop words, and optional stemmer.
    /// </summary>
    /// <param name="tokeniser">The tokeniser used to split input text into raw tokens.</param>
    /// <param name="stopWords">Stop words to remove, or <see langword="null"/> to use the default English list.</param>
    /// <param name="stemmer">Optional stemmer to reduce tokens to their root form, or <see langword="null"/> to skip stemming.</param>
    /// <param name="keywordMarker">Optional keyword marker used to skip stemming for selected token text.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="tokeniser"/> is <see langword="null"/>.</exception>
    public LanguageAnalyser(ISpanTokeniser tokeniser, IEnumerable<string>? stopWords, ISpanStemmer? stemmer, KeywordMarkerFilter? keywordMarker = null)
        : this(tokeniser, stopWords, stemmer, keywordMarker, analysisId: null)
    {
    }

    /// <summary>Creates a built-in pipeline with a known identity (<see cref="AnalyserFactory"/>).</summary>
    internal LanguageAnalyser(
        ISpanTokeniser tokeniser, IEnumerable<string>? stopWords, ISpanStemmer? stemmer, KeywordMarkerFilter? keywordMarker, string? analysisId,
        TextFolding? folding = null, bool foldStems = false)
    {
        AnalysisId = analysisId;
        ArgumentNullException.ThrowIfNull(tokeniser);
        List<ISpanTokenFilter> filters = [new LowercaseFilter()];
        if (folding is not null && !foldStems)
        {
            // The stop words are written in normal spelling, and meet folded words.
            filters.Add(new TextFoldingFilter(folding));
            stopWords = stopWords?.Select(folding.Fold);
        }

        filters.Add(new StopWordFilter(stopWords));
        if (stemmer is not null)
            filters.Add(new StemTokenFilter(stemmer, keywordMarker));
        // Some stemmers need the accents to know an ending.
        if (folding is not null && foldStems)
            filters.Add(new TextFoldingFilter(folding));
        _inner = new Analyser(tokeniser, [.. filters]);
    }

    /// <inheritdoc/>
    public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
    {
        _inner.Analyse(input, sink);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Lower-cases one word and changes its letters as the stemmer does (<c>Häuser</c> becomes <c>hauser</c>
    /// in German), but keeps its ending. A custom stemmer that changes letters should implement
    /// <see cref="ITermNormaliser"/> too.
    /// </remarks>
    public bool TryNormalise(ReadOnlySpan<char> input, out string normalised) => _inner.TryNormalise(input, out normalised);

    /// <inheritdoc/>
    public IAnalyser CreateThreadLocalAnalyser()
    {
        var copy = _inner.CreateThreadLocalAnalyser();
        return AnalysisId is null ? copy : AnalysisIdentity.Assign(copy, AnalysisId);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Set for the pipelines <see cref="AnalyserFactory.Create(string)"/> returns, and
    /// <see langword="null"/> for a <see cref="LanguageAnalyser"/> built directly, because its parts are
    /// the caller's choice. Use <see cref="AnalysisIdentity.Assign"/> to identify a custom pipeline.
    /// </remarks>
    public string? AnalysisId { get; }
}
