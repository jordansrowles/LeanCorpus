using System.Diagnostics;
using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;
using Rowles.LeanCorpus.ReleaseBenchmarks.Engines;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Scenarios;

/// <summary>
/// Searches at a fixed arrival rate while one producer ingests, commits and refreshes. BenchmarkDotNet reports
/// iteration means, so this scenario measures each request itself to report tail latency. Latency counts from
/// the scheduled arrival, so a stall also delays every request queued behind it.
/// </summary>
public static class MixedScenario
{
    private const int SearchesPerSecond = 50;
    private const int DocumentsPerCommit = 5_000;

    public static void Measure()
    {
        var run = ReleaseRun.Current;
        var duration = TimeSpan.FromSeconds(run.Request.Smoke ? 3 : 60);
        var records = ReleaseCorpus.Read(run.Request.RecordsPath, 20_000)
            .Select(static (record, index) => record with { Id = $"mixed-{index}" }).ToArray();
        run.CopySharedIndexToScratch();
        var readers = new ReaderWriterLockSlim();
        var reader = run.Engine.OpenReader(run.ScratchIndex);
        var writer = run.Engine.OpenWriter(run.ScratchIndex);
        try
        {
            for (var warmup = 0; warmup < ReleaseQueries.FamilySize; warmup++)
                reader.And(run.Queries.HighMedPairs[warmup]);

            var latencies = new double[(int)(duration.TotalSeconds * SearchesPerSecond)];
            long ingested = 0, commits = 0, ingestTicks = 0;
            Exception? failure = null;
            using var stop = new CancellationTokenSource();
            var started = Stopwatch.GetTimestamp();
            var producer = new Thread(() =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        writer.Add(records[ingested % records.Length] with { Id = $"mixed-{ingested}" });
                        if (++ingested % DocumentsPerCommit != 0)
                            continue;
                        writer.Commit();
                        commits++;
                        var refreshed = run.Engine.OpenReader(run.ScratchIndex);
                        readers.EnterWriteLock();
                        (reader, refreshed) = (refreshed, reader);
                        readers.ExitWriteLock();
                        refreshed.Dispose();
                    }
                    ingestTicks = Stopwatch.GetTimestamp() - started;
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            });
            producer.Start();

            for (var request = 0; request < latencies.Length; request++)
            {
                var arrival = started + request * Stopwatch.Frequency / SearchesPerSecond;
                WaitUntil(arrival);
                readers.EnterReadLock();
                try
                {
                    reader.And(run.Queries.HighMedPairs[request % ReleaseQueries.FamilySize]);
                }
                finally
                {
                    readers.ExitReadLock();
                }
                latencies[request] = Stopwatch.GetElapsedTime(arrival).TotalNanoseconds;
            }
            stop.Cancel();
            producer.Join();
            if (failure is not null)
                throw new InvalidOperationException("Ingest failed during the mixed workload.", failure);

            writer.Commit();
            using (var final = run.Engine.OpenReader(run.ScratchIndex))
                if (final.Lookup($"mixed-{ingested - 1}") is null)
                    throw new InvalidDataException("The last ingested document is not visible after the mixed workload.");

            Array.Sort(latencies);
            run.Metrics["searchesPerSecondOffered"] = SearchesPerSecond;
            run.Metrics["searches"] = latencies.Length;
            run.Metrics["searchLatencyP50Nanoseconds"] = Percentile(latencies, 0.50);
            run.Metrics["searchLatencyP95Nanoseconds"] = Percentile(latencies, 0.95);
            run.Metrics["searchLatencyP99Nanoseconds"] = Percentile(latencies, 0.99);
            run.Metrics["searchLatencyMaxNanoseconds"] = latencies[^1];
            run.Metrics["ingestedDocuments"] = ingested;
            run.Metrics["commits"] = commits;
            run.Metrics["ingestDocumentsPerSecond"] = ingested / ((double)ingestTicks / Stopwatch.Frequency);
        }
        finally
        {
            reader.Dispose();
            writer.Dispose();
            readers.Dispose();
            run.DeleteScratch();
        }
    }

    /// <summary>Sleeping rounds down to whole milliseconds, so the last part is spun to avoid an early request.</summary>
    private static void WaitUntil(long timestamp)
    {
        var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), timestamp) - TimeSpan.FromMilliseconds(1);
        if (wait > TimeSpan.Zero)
            Thread.Sleep(wait);
        while (Stopwatch.GetTimestamp() < timestamp)
            Thread.SpinWait(20);
    }

    internal static double Percentile(double[] sorted, double fraction) =>
        sorted[Math.Clamp((int)Math.Ceiling(fraction * sorted.Length) - 1, 0, sorted.Length - 1)];
}
