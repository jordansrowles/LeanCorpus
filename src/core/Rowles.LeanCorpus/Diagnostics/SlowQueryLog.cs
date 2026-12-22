using System.Text.Json;
using System.Threading.Channels;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// Logs individual queries that exceed a configurable latency threshold.
/// Output is one JSON object per line (JSON Lines format).
/// Writes are offloaded to a background channel consumer so slow disk I/O
/// never blocks the search hot path. This background logger is unsupported in browser WebAssembly.
/// </summary>
public sealed class SlowQueryLog : IDisposable
{
    private readonly TextWriter _writer;
    private readonly bool _ownsWriter;
    private readonly Channel<SlowQueryEntry> _channel;
    private readonly Task _writeTask;
    private int _disposed;

    /// <summary>Minimum elapsed milliseconds before a query is logged.</summary>
    public double ThresholdMs { get; }

    /// <summary>
    /// Whether each entry explains the score of the query's best hit. Only <see cref="Search.Queries.TermQuery"/> and
    /// <see cref="Search.Queries.VectorQuery"/> can be explained; entries for other queries, and for queries
    /// without hits, have no explanation. Explaining runs on the searching thread after the query is timed,
    /// and for a vector query costs about as much as the query itself. Default: <see langword="false"/>.
    /// </summary>
    public bool IncludeExplain { get; init; }

    /// <summary>Creates a slow query log that writes to the given <see cref="TextWriter"/>.</summary>
    public SlowQueryLog(double thresholdMs, TextWriter writer, bool ownsWriter = false)
    {
        ThrowIfBrowser();
        ArgumentOutOfRangeException.ThrowIfNegative(thresholdMs);
        ThresholdMs = thresholdMs;
        _writer = writer;
        _ownsWriter = ownsWriter;

        _channel = Channel.CreateBounded<SlowQueryEntry>(new BoundedChannelOptions(1024)
        {
            FullMode = BoundedChannelFullMode.DropWrite
        });
        _writeTask = Task.Run(WriteLoop);
    }

    /// <summary>Creates a slow query log that appends to a file.</summary>
    public static SlowQueryLog ToFile(double thresholdMs, string filePath)
    {
        ThrowIfBrowser();
        var writer = FileOpenRetry.OpenAppendText(filePath);
        return new SlowQueryLog(thresholdMs, writer, ownsWriter: true);
    }

    private static void ThrowIfBrowser()
    {
        if (OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException("The background slow-query log is unsupported in a browser. Use application diagnostics, metrics or activities.");
    }

    /// <summary>
    /// Whether a query that took <paramref name="elapsed"/> reaches the threshold and should be logged.
    /// </summary>
    internal bool IsSlow(TimeSpan elapsed) => elapsed.TotalMilliseconds >= ThresholdMs;

    /// <summary>Enqueues a log entry for asynchronous writing. Never blocks on disk I/O.</summary>
    internal void Log(Search.Query query, TimeSpan elapsed, int totalHits, string? explanation)
    {
        var entry = new SlowQueryEntry
        {
            Timestamp = DateTime.UtcNow,
            QueryType = query.GetType().Name,
            Query = query.ToString() ?? query.GetType().Name,
            ElapsedMs = Math.Round(elapsed.TotalMilliseconds, 2),
            TotalHits = totalHits,
            Explanation = explanation
        };

        _channel.Writer.TryWrite(entry);
    }

    private async Task WriteLoop()
    {
        while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (_channel.Reader.TryRead(out var entry))
            {
                string json = JsonSerializer.Serialize(entry, LeanCorpusJsonContext.Default.SlowQueryEntry);
                _writer.WriteLine(json);
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        _channel.Writer.Complete();
        _writeTask.GetAwaiter().GetResult();
        _writer.Flush();
        if (_ownsWriter) _writer.Dispose();
    }
}
