namespace Rowles.LeanCorpus.Analysis.Analysers;

/// <summary>
/// Analyser that splits text only on whitespace and applies no token filters.
/// </summary>
public sealed class WhitespaceAnalyser : IThreadLocalAnalyser
{
    private readonly WhitespaceTokeniser _tokeniser = new();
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
    public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
    {
        _tokeniser.TokeniseOffsets(input, _offsetBuf);

        for (int i = 0; i < _offsetBuf.Count; i++)
        {
            var (start, end) = _offsetBuf[i];
            sink.Add(input[start..end], start, end);
        }
    }
}
