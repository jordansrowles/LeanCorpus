using System.Buffers;
using Rowles.LeanCorpus.Analysis.Stemmers;

namespace Rowles.LeanCorpus.Analysis.Filters;

/// <summary>
/// Applies an <see cref="ISpanStemmer"/> to each token in the list.
/// Useful as a drop-in filter in the composable <see cref="Analysers.Analyser"/> pipeline.
/// </summary>
public sealed class StemTokenFilter : ISpanTokenFilter, IReusableAnalysisFilter
{
    private readonly ISpanStemmer _stemmer;
    private readonly KeywordMarkerFilter? _keywordMarker;

    /// <summary>The stemmer applied to each token.</summary>
    internal ISpanStemmer Stemmer => _stemmer;

    /// <summary>
    /// Initialises a new <see cref="StemTokenFilter"/> that stems all tokens.
    /// </summary>
    public StemTokenFilter(ISpanStemmer stemmer)
    {
        _stemmer = stemmer ?? throw new ArgumentNullException(nameof(stemmer));
    }

    /// <summary>
    /// Initialises a new <see cref="StemTokenFilter"/> with an optional keyword marker.
    /// Tokens recognised by <paramref name="keywordMarker"/> are passed through unchanged.
    /// </summary>
    public StemTokenFilter(ISpanStemmer stemmer, KeywordMarkerFilter? keywordMarker)
    {
        _stemmer = stemmer ?? throw new ArgumentNullException(nameof(stemmer));
        _keywordMarker = keywordMarker;
    }

    /// <inheritdoc/>
    public void Apply(
        ReadOnlySpan<char> text,
        int startOffset,
        int endOffset,
        string type,
        int positionIncrement,
        byte[]? payload,
        ISpanTokenSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);

        if (_keywordMarker is not null && _keywordMarker.IsKeyword(text))
        {
            sink.Add(text, startOffset, endOffset, type, positionIncrement, payload);
            return;
        }

        const int StackThreshold = 128;
        char[]? rented = null;
        try
        {
            int bufSize = text.Length + 1; // +1 for rare expansion cases (e.g. German ß→ss)
            Span<char> buf = bufSize <= StackThreshold
                ? stackalloc char[bufSize]
                : (rented = ArrayPool<char>.Shared.Rent(bufSize)).AsSpan(0, bufSize);

            // Use StemPreLowered when available to skip the redundant ToLowerInvariant loop.
            var ks = _stemmer as KStemmer;
            int len = ks is not null
                ? ks.StemPreLowered(text, buf)
                : _stemmer.Stem(text, buf);

            // A stem can be longer than its word (German expands each ß to ss). ISpanStemmer returns
            // -1 without writing when the buffer is too small, so retry with larger buffers up to the
            // bound documented on ISpanStemmer.Stem.
            int maxSize = MaxStemLength(text.Length);
            while (len < 0 && bufSize < maxSize)
            {
                if (rented is not null) { ArrayPool<char>.Shared.Return(rented); rented = null; }
                bufSize = Math.Min(maxSize, Math.Max(16, bufSize * 2));
                rented = ArrayPool<char>.Shared.Rent(bufSize);
                buf = rented.AsSpan(0, bufSize);
                len = ks is not null
                    ? ks.StemPreLowered(text, buf)
                    : _stemmer.Stem(text, buf);
            }

            if (len < 0)
            {
                // Keeping the unstemmed token would silently change the analysis, so fail loudly.
                throw new InvalidOperationException(
                    $"Stemmer '{_stemmer.GetType().FullName}' did not produce a stem for a {text.Length}-character token " +
                    $"within {maxSize} characters. A stem may be at most 8 times the word length plus 64 characters (see ISpanStemmer.Stem).");
            }

            // Snowball's Greek leaves nothing of a few words, and all of them would find each other.
            bool nothingLeft = len == 0 && _stemmer is GreekStemmer;

            // A stem can be as long as its word and still be another one: "foot" for "feet".
            if (nothingLeft || (len == text.Length && buf[..len].SequenceEqual(text)))
            {
                sink.Add(text, startOffset, endOffset, type, positionIncrement, payload);
            }
            else
            {
                sink.Add(buf[..len], startOffset, endOffset, type, positionIncrement, payload);
            }
        }
        finally
        {
            if (rented is not null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>The longest stem the filter accepts for a word, as documented on <see cref="ISpanStemmer.Stem"/>.</summary>
    internal static int MaxStemLength(int wordLength) => checked((wordLength * 8) + 64);

    /// <inheritdoc/>
    public ISpanTokenFilter Clone()
    {
        ISpanStemmer stemmer = _stemmer switch
        {
            IThreadLocalSpanStemmer owned => owned.CreateThreadLocalStemmer()
                ?? throw new InvalidOperationException("The stemmer ownership factory returned null."),
            IShareableSpanStemmer => _stemmer,
            _ => throw new InvalidOperationException(
                $"Stemmer '{_stemmer.GetType().FullName}' has no explicit concurrent ownership contract.")
        };
        return new StemTokenFilter(stemmer, _keywordMarker);
    }

}
