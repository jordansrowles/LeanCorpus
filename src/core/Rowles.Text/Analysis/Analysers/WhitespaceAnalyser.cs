namespace Rowles.LeanCorpus.Analysis.Analysers;

/// <summary>
/// Analyser that splits text only on whitespace and applies no token filters.
/// </summary>
public sealed class WhitespaceAnalyser : IThreadLocalAnalyser, ITermNormaliser
{
    private readonly List<(int Start, int End)> _offsetBuf = new();
    private readonly int _internCacheSize;

    /// <summary>
    /// Initialises a new <see cref="WhitespaceAnalyser"/>.
    /// </summary>
    /// <param name="internCacheSize">Has no effect: the analyser passes tokens on without creating strings. It must not be negative.</param>
    public WhitespaceAnalyser(int internCacheSize = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(internCacheSize);
        _internCacheSize = internCacheSize;
    }

    /// <inheritdoc/>
    public IAnalyser CreateThreadLocalAnalyser() => new WhitespaceAnalyser(_internCacheSize);

    /// <inheritdoc/>
    public bool TryNormalise(ReadOnlySpan<char> input, out string normalised)
    {
        WhitespaceTokeniser.TokeniseOffsets(input, _offsetBuf);
        bool isOneWord = _offsetBuf.Count == 1 && _offsetBuf[0] == (0, input.Length);
        normalised = isOneWord ? input.ToString() : string.Empty;
        return isOneWord;
    }

    /// <inheritdoc/>
    public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
    {
        WhitespaceTokeniser.TokeniseOffsets(input, _offsetBuf);

        for (int i = 0; i < _offsetBuf.Count; i++)
        {
            var (start, end) = _offsetBuf[i];
            sink.Add(input[start..end], start, end);
        }
    }
}
