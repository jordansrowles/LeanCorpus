namespace Rowles.LeanCorpus.Analysis.Filters;

/// <summary>
/// Carries the position increments of removed tokens to the next token a filter keeps, so removing a
/// token leaves a gap instead of closing it (ADR043).
/// </summary>
internal struct RemovedPositions
{
    private int _pending;

    /// <summary>Records a removed token's increment.</summary>
    internal void Add(int positionIncrement) => _pending = checked(_pending + positionIncrement);

    /// <summary>Returns a kept token's increment including the pending gap, and clears the gap.</summary>
    internal int Take(int positionIncrement)
    {
        int pending = _pending;
        _pending = 0;
        return checked(positionIncrement + pending);
    }

    /// <summary>Drops the gap left by removals at the end of a document.</summary>
    internal void Clear() => _pending = 0;
}
