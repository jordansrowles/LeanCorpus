using System.Collections.Frozen;

namespace Rowles.LeanCorpus.Analysis.Filters;

/// <summary>
/// Removes any token whose text is not present in the configured keep-word set.
/// </summary>
/// <remarks>
/// A removed token passes its position increment on to the next kept token, so a phrase does not match across
/// it. The pending gap is per-call state, so an instance must not be shared between threads when it is called
/// directly. <see cref="Analysers.Analyser"/> gives every thread its own copy.
/// </remarks>
public sealed class KeepWordFilter : ISpanTokenFilter, IReusableAnalysisFilter
{
    private readonly FrozenSet<string> _words;
    private RemovedPositions _removed;

    /// <summary>
    /// Initialises a new <see cref="KeepWordFilter"/>.
    /// </summary>
    /// <param name="words">Words to keep in the token stream.</param>
    public KeepWordFilter(IEnumerable<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        _words = words.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    private KeepWordFilter(FrozenSet<string> words) => _words = words;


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
        if (_words.GetAlternateLookup<ReadOnlySpan<char>>().Contains(text))
            sink.Add(text, startOffset, endOffset, type, _removed.Take(positionIncrement), payload);
        else
            _removed.Add(positionIncrement);
    }

    /// <inheritdoc/>
    public void Finish(ISpanTokenSink sink) => _removed.Clear();

    /// <inheritdoc/>
    public ISpanTokenFilter Clone() => new KeepWordFilter(_words);
}
