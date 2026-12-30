namespace Rowles.LeanCorpus.Analysis.Analysers;

/// <summary>
/// Analyser that splits text into letter-only tokens and lowercases them without stop-word removal.
/// </summary>
public sealed class SimpleAnalyser : IThreadLocalAnalyser, ITermNormaliser
{
    private readonly List<(int Start, int End)> _offsetBuf = new();
    private readonly int _internCacheSize;
    private readonly char[] _lowerBuf = new char[256];

    /// <summary>
    /// Initialises a new <see cref="SimpleAnalyser"/>.
    /// </summary>
    /// <param name="internCacheSize">Has no effect: the analyser passes tokens on without creating strings. It must not be negative.</param>
    public SimpleAnalyser(int internCacheSize = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(internCacheSize);
        _internCacheSize = internCacheSize;
    }

    /// <inheritdoc/>
    public IAnalyser CreateThreadLocalAnalyser() => new SimpleAnalyser(_internCacheSize);

    /// <inheritdoc/>
    public bool TryNormalise(ReadOnlySpan<char> input, out string normalised)
    {
        LetterTokeniser.TokeniseOffsets(input, _offsetBuf);
        bool isOneWord = _offsetBuf.Count == 1 && _offsetBuf[0] == (0, input.Length);
        normalised = isOneWord ? input.ToString().ToLowerInvariant() : string.Empty;
        return isOneWord;
    }

    /// <inheritdoc/>
    public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
    {
        LetterTokeniser.TokeniseOffsets(input, _offsetBuf);

        for (int i = 0; i < _offsetBuf.Count; i++)
        {
            var (start, end) = _offsetBuf[i];
            int length = end - start;
            // A longer array is not kept, because a text that needs one is rare.
            Span<char> lower = length <= _lowerBuf.Length ? _lowerBuf.AsSpan(0, length) : new char[length];
            input[start..end].ToLowerInvariant(lower);
            sink.Add(lower, start, end);
        }
    }
}
