using System.Buffers;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;
using Rowles.LeanCorpus.ReleaseBenchmarks.Engines;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Scenarios;

/// <summary>Shared bookkeeping for scenarios where one operation is a whole index build or rewrite.</summary>
public abstract class IndexingScenario
{
    private long allocatedBefore;
    private long allocatedTotal;
    private int iterations;

    protected static ReleaseRun Run => ReleaseRun.Current;

    protected void StartIteration()
    {
        ClearSharedFlagArrays();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
    }

    protected void FinishIteration()
    {
        allocatedTotal += GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        iterations++;
        Run.Metrics["allocatedBytesPerOperation"] = (double)allocatedTotal / iterations;
        Run.Metrics["segments"] = Run.Engine.CountSegments(Run.ScratchIndex);
        Run.Metrics["indexBytes"] = ReleaseRun.DirectoryBytes(Run.ScratchIndex);
    }

    /// <summary>
    /// LeanCorpus before 3.1.1 rented a flag array from the shared pool without clearing it, and dropped stored
    /// fields whose flag another library had left set. BenchmarkDotNet leaves such arrays behind, so they are
    /// cleared for every engine before the timed region.
    /// </summary>
    private static void ClearSharedFlagArrays()
    {
        const int RentedPerSize = 512;
        for (var size = 16; size <= 256; size *= 2)
        {
            var rented = new bool[RentedPerSize][];
            for (var index = 0; index < rented.Length; index++)
                rented[index] = ArrayPool<bool>.Shared.Rent(size);
            foreach (var array in rented)
                ArrayPool<bool>.Shared.Return(array, clearArray: true);
        }
    }

    /// <summary>Opens the finished index and proves that evenly spaced documents are visible by ID.</summary>
    protected static void VerifyDocuments(string path, IReadOnlyList<ReleaseRecord> records)
    {
        const int Samples = 1_000;
        using var reader = Run.Engine.OpenReader(path);
        for (var sample = 0; sample < Samples; sample++)
        {
            var record = records[(int)((long)sample * (records.Count - 1) / (Samples - 1))];
            if (!reader.HasStoredFields(record))
                throw new InvalidDataException($"Document '{record.Id}' is missing, duplicated or has wrong stored fields after indexing.");
        }
        Run.Metrics["verifiedDocuments"] = Samples;
    }
}

public class IngestScenario : IndexingScenario
{
    protected ReleaseRecord[] Records { get; private set; } = [];

    [GlobalSetup]
    public void Load()
    {
        Records = [.. ReleaseCorpus.Read(Run.Request.RecordsPath)];
        Run.Metrics["documents"] = Records.Length;
        Run.Metrics["textBytes"] = Records.Sum(static record => (double)System.Text.Encoding.UTF8.GetByteCount(record.Text));
        Run.Metrics["residentBytesBeforeIngest"] = ProcessMemory.ResidentBytes();
        ProcessMemory.ResetPeak();
    }

    [IterationSetup]
    public void Prepare()
    {
        Run.ResetScratch();
        StartIteration();
    }

    [IterationCleanup]
    public void Finish() => FinishIteration();

    /// <summary>Opens a writer, adds every document, commits and closes, so deferred work cannot escape the timing.</summary>
    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public virtual int Ingest()
    {
        using var writer = Run.Engine.OpenWriter(Run.ScratchIndex);
        foreach (var record in Records)
            writer.Add(record);
        writer.Commit();
        return Records.Length;
    }

    [GlobalCleanup]
    public void KeepIndex()
    {
        Run.Metrics["peakResidentBytes"] = ProcessMemory.PeakResidentBytes();
        VerifyDocuments(Run.ScratchIndex, Records);
        Keep();
    }

    protected virtual void Keep()
    {
        if (Directory.Exists(Run.SharedIndex))
            Directory.Delete(Run.SharedIndex, recursive: true);
        Directory.Move(Run.ScratchIndex, Run.SharedIndex);
    }
}

public class ConcurrentIngestScenario : IngestScenario
{
    private const int Producers = 4;

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public override int Ingest()
    {
        using var writer = Run.Engine.OpenWriter(Run.ScratchIndex);
        var next = -1;
        var threads = new Thread[Producers];
        Exception? failure = null;
        for (var index = 0; index < threads.Length; index++)
        {
            threads[index] = new Thread(() =>
            {
                try
                {
                    for (int record; (record = Interlocked.Increment(ref next)) < Records.Length;)
                        writer.Add(Records[record]);
                }
                catch (Exception exception)
                {
                    Interlocked.CompareExchange(ref failure, exception, null);
                }
            });
            threads[index].Start();
        }
        foreach (var thread in threads)
            thread.Join();
        if (failure is not null)
            throw new InvalidOperationException("A concurrent producer failed.", failure);
        writer.Commit();
        return Records.Length;
    }

    protected override void Keep() => Run.DeleteScratch();
}

public class ForceMergeScenario : IndexingScenario
{
    [GlobalSetup]
    public void Describe()
    {
        Run.Metrics["segmentsBefore"] = Run.Engine.CountSegments(Run.SharedIndex);
        Run.Metrics["indexBytesBefore"] = ReleaseRun.DirectoryBytes(Run.SharedIndex);
    }

    [IterationSetup]
    public void Prepare()
    {
        Run.CopySharedIndexToScratch();
        StartIteration();
    }

    [IterationCleanup]
    public void Finish() => FinishIteration();

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public void ForceMerge()
    {
        using var writer = Run.Engine.OpenWriter(Run.ScratchIndex);
        writer.ForceMerge();
        writer.Commit();
    }

    [GlobalCleanup]
    public void Clean() => Run.DeleteScratch();
}

/// <summary>
/// Updates 200 documents by ID and deletes 40 others, spread evenly over the index, then commits, reopens and
/// searches. The counts are small because several releases spend 0.1 to 0.6 s on every update.
/// </summary>
public class UpdateChurnScenario : IndexingScenario
{
    private const int Updates = 200;
    private const int Deletes = 40;
    private ReleaseRecord[] updates = [];
    private string[] deletes = [];

    [GlobalSetup]
    public void Load()
    {
        ReleaseRecord[] records = [.. ReleaseCorpus.Read(Run.Request.RecordsPath)];
        updates = [.. Enumerable.Range(0, Updates).Select(index => records[(int)((long)index * records.Length / Updates)])
            .Select(static record => record with { Title = "Updated " + record.Title })];
        // The offset keeps every deleted document clear of the updated ones.
        deletes = [.. Enumerable.Range(0, Deletes).Select(index =>
            records[(int)((long)index * records.Length / Deletes) + (records.Length / Updates / 2)].Id)];
        if (updates.Select(static record => record.Id).Intersect(deletes).Any())
            throw new InvalidDataException("The corpus is too small to keep updates and deletes apart.");
        Run.Metrics["updatedDocuments"] = updates.Length;
        Run.Metrics["deletedDocuments"] = deletes.Length;
    }

    [IterationSetup]
    public void Prepare()
    {
        Run.CopySharedIndexToScratch();
        StartIteration();
    }

    [IterationCleanup]
    public void Finish() => FinishIteration();

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public void UpdateDeleteCommitSearch()
    {
        using var writer = Run.Engine.OpenWriter(Run.ScratchIndex);
        foreach (var record in updates)
            writer.Update(record);
        foreach (var id in deletes)
            writer.Delete(id);
        writer.Commit();
        using var reader = Run.Engine.OpenReader(Run.ScratchIndex);
        if (reader.Lookup(updates[^1].Id) != updates[^1].Title)
            throw new InvalidDataException("The last update is not visible after commit and reopen.");
    }

    [GlobalCleanup]
    public void Verify()
    {
        using (var reader = Run.Engine.OpenReader(Run.ScratchIndex))
        {
            if (updates.Any(record => !reader.HasStoredFields(record)))
                throw new InvalidDataException("An update is missing after commit and reopen.");
            if (deletes.Any(id => reader.Lookup(id) is not null))
                throw new InvalidDataException("A deleted document is still visible.");
        }
        Run.DeleteScratch();
    }
}
