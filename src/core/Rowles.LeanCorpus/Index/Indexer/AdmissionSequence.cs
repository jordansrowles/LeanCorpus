namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// The writer's in-memory admission order (ADR061). Every buffered document and every queued
/// delete takes a number from this counter; a delete applies only to documents with a lower
/// number. Numbers are never persisted and restart with each writer instance.
/// </summary>
internal sealed class AdmissionSequence
{
    private long _last;

    /// <summary>The most recently issued number, or zero when none has been issued.</summary>
    internal long Current => Volatile.Read(ref _last);

    /// <summary>Issues the next number.</summary>
    internal long Next() => Interlocked.Increment(ref _last);

    /// <summary>Issues <paramref name="count"/> contiguous numbers and returns the first.</summary>
    internal long Reserve(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return Interlocked.Add(ref _last, count) - count + 1;
    }
}
