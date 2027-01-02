using System.Runtime.ExceptionServices;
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
    // The first write that failed. Only the write loop sets it, and Dispose reads it after that loop has ended.
    private Exception? _writeFailure;

    /// <summary>Minimum elapsed milliseconds before a query is logged.</summary>
    public double ThresholdMs { get; }

    /// <summary>
    /// Whether each entry explains the score of the query's best hit. Only <see cref="Search.Queries.TermQuery"/> and
    /// <see cref="Search.Queries.VectorQuery"/> can be explained; entries for other queries, and for queries
    /// without hits, have no explanation. Explaining runs on the searching thread after the query is timed,
    /// and for a vector query costs about as much as the query itself. The explanation of a term query names
    /// the term. Default: <see langword="false"/>.
    /// </summary>
    public bool IncludeExplain { get; init; }

    /// <summary>
    /// Whether each entry holds the text of the query, such as <c>+body:run -title:"red apple"~2</c>, cut at 4,096
    /// characters. Searches can hold personal data, so only the type of the query is recorded unless you turn this
    /// on. Default: <see langword="false"/>.
    /// </summary>
    public bool IncludeQueryText { get; init; }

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
            Query = QueryText.For(query, IncludeQueryText),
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
                try
                {
                    _writer.WriteLine(JsonSerializer.Serialize(entry, LeanCorpusJsonContext.Default.SlowQueryEntry));
                }
                catch (Exception ex)
                {
                    // A full disk can have room again later, so one failure does not end the log.
                    _writeFailure ??= ex;
                }
            }
        }
    }

    /// <summary>Writes what is waiting and closes the file. Throws the first failure of any write.</summary>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        _channel.Writer.Complete();
        try
        {
            _writeTask.GetAwaiter().GetResult();
            _writer.Flush();
        }
        catch (Exception ex)
        {
            _writeFailure ??= ex;
        }

        try
        {
            if (_ownsWriter) _writer.Dispose();
        }
        catch (Exception ex)
        {
            _writeFailure ??= ex;
        }

        if (_writeFailure is not null)
            ExceptionDispatchInfo.Throw(_writeFailure);
    }
}
