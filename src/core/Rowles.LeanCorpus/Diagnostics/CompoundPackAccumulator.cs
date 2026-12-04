using System.Diagnostics;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// Writer-owned running totals of compound packing. Flushes and merges add to it explicitly, so a
/// commit can attribute packing to its own call or to background work without a global observer.
/// </summary>
internal sealed class CompoundPackAccumulator
{
    private long _packs;
    private long _members;
    private long _inputBytes;
    private long _outputBytes;
    private long _elapsedTicks;

    internal void Add(in CompoundPackMeasurement measurement)
    {
        Interlocked.Increment(ref _packs);
        Interlocked.Add(ref _members, measurement.Members);
        Interlocked.Add(ref _inputBytes, measurement.InputBytes);
        Interlocked.Add(ref _outputBytes, measurement.OutputBytes);
        Interlocked.Add(ref _elapsedTicks, measurement.ElapsedTicks);
    }

    internal CompoundPackTotals Snapshot() => new(
        (int)Interlocked.Read(ref _packs),
        (int)Interlocked.Read(ref _members),
        Interlocked.Read(ref _inputBytes),
        Interlocked.Read(ref _outputBytes),
        TimeSpan.FromSeconds(Interlocked.Read(ref _elapsedTicks) / (double)Stopwatch.Frequency));

    internal static CompoundPackTotals Subtract(CompoundPackTotals later, CompoundPackTotals earlier) => new(
        later.Packs - earlier.Packs,
        later.Members - earlier.Members,
        later.InputBytes - earlier.InputBytes,
        later.OutputBytes - earlier.OutputBytes,
        later.Elapsed - earlier.Elapsed);
}
