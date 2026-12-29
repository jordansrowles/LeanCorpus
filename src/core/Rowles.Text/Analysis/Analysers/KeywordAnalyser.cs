namespace Rowles.LeanCorpus.Analysis.Analysers;

/// <summary>
/// Analyser that treats the complete input as a single token.
/// </summary>
public sealed class KeywordAnalyser : IThreadLocalAnalyser, ITermNormaliser
{
    private readonly int _internCacheSize;

    /// <summary>
    /// Initialises a new <see cref="KeywordAnalyser"/>.
    /// </summary>
    /// <param name="internCacheSize">Has no effect: the analyser passes tokens on without creating strings. It must not be negative.</param>
    public KeywordAnalyser(int internCacheSize = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(internCacheSize);
        _internCacheSize = internCacheSize;
    }

    /// <inheritdoc/>
    public IAnalyser CreateThreadLocalAnalyser() => new KeywordAnalyser(_internCacheSize);
    /// <inheritdoc/>
    public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
    {
        if (!input.IsEmpty)
            sink.Add(input, 0, input.Length);
    }

    /// <inheritdoc/>
    public bool TryNormalise(ReadOnlySpan<char> input, out string normalised)
    {
        if (input.IsEmpty)
        {
            normalised = string.Empty;
            return false;
        }

        normalised = input.ToString();
        return true;
    }

}
