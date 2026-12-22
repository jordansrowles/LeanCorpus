using System.Collections.Frozen;

namespace Rowles.LeanCorpus.Analysis.Filters;

/// <summary>
/// Filters tokens by extensible token type.
/// </summary>
/// <remarks>
/// A removed token passes its position increment on to the next kept token, so a phrase does not match across
/// it. The pending gap is per-call state, so an instance must not be shared between threads when it is called
/// directly. <see cref="Analysers.Analyser"/> gives every thread its own copy.
/// </remarks>
public sealed class TypeTokenFilter : ISpanTokenFilter, IReusableAnalysisFilter
{
    private readonly FrozenSet<string> _types;
    private readonly bool _keepMatching;
    private RemovedPositions _removed;

    /// <summary>
    /// Initialises a new <see cref="TypeTokenFilter"/>.
    /// </summary>
    /// <param name="types">Token types to keep or remove.</param>
    /// <param name="keepMatching">When true, keeps matching types. When false, removes matching types.</param>
    public TypeTokenFilter(IEnumerable<string> types, bool keepMatching = true)
    {
        ArgumentNullException.ThrowIfNull(types);
        _types = types.Select(Token.ValidateType).ToFrozenSet(StringComparer.Ordinal);
        _keepMatching = keepMatching;
    }

    private TypeTokenFilter(FrozenSet<string> types, bool keepMatching)
    {
        _types = types;
        _keepMatching = keepMatching;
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
        bool match = _types.Contains(type);
        if (_keepMatching == match)
            sink.Add(text, startOffset, endOffset, type, _removed.Take(positionIncrement), payload);
        else
            _removed.Add(positionIncrement);
    }

    /// <inheritdoc/>
    public void Finish(ISpanTokenSink sink) => _removed.Clear();

    /// <inheritdoc/>
    public ISpanTokenFilter Clone() => new TypeTokenFilter(_types, _keepMatching);
}
