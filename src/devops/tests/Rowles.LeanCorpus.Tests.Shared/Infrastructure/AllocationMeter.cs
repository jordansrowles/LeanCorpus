namespace Rowles.LeanCorpus.Tests.Shared.Infrastructure;

/// <summary>Measures what an action allocates on the current thread.</summary>
public static class AllocationMeter
{
    /// <summary>How often <see cref="Lowest"/> runs its action.</summary>
    public const int Runs = 5;

    /// <summary>
    /// Returns the lowest number of bytes that one of five runs allocated. A garbage collection during a run can count
    /// the rest of the thread's 8 KB allocation block, or make a pool buy a new buffer. An action that allocates
    /// does so in every run, so the lowest still shows it.
    /// </summary>
    public static long Lowest(Action action)
    {
        long lowest = long.MaxValue;
        for (int run = 0; run < Runs; run++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            action();
            lowest = Math.Min(lowest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return lowest;
    }
}
