using System.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

/// <summary>
/// The most recent span summaries, in a fixed ring. A summary keeps the span's name, timing, status, error type and
/// index tag only; other tags, which may hold query text or document values, are never read.
/// </summary>
internal sealed class TelemetryTraceBuffer
{
    /// <summary>The span tag that names an index.</summary>
    internal const string IndexTag = "index";

    /// <summary>The span tag that names the failure.</summary>
    internal const string ErrorTypeTag = "error.type";

    private readonly TelemetrySpan?[] _spans;
    private long _next;

    internal TelemetryTraceBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _spans = new TelemetrySpan?[capacity];
    }

    /// <summary>The number of summaries kept.</summary>
    internal int Count => (int)Math.Min(Interlocked.Read(ref _next), _spans.Length);

    /// <summary>Keeps a summary of a finished span.</summary>
    internal void Add(Activity activity)
    {
        var span = new TelemetrySpan(
            activity.Source.Name,
            activity.DisplayName,
            new DateTimeOffset(activity.StartTimeUtc, TimeSpan.Zero),
            activity.Duration.TotalMilliseconds,
            activity.Status switch
            {
                ActivityStatusCode.Ok => "ok",
                ActivityStatusCode.Error => "error",
                _ => "unset",
            },
            activity.GetTagItem(IndexTag) as string,
            activity.GetTagItem(ErrorTypeTag) as string,
            activity.TraceId.ToHexString(),
            activity.SpanId.ToHexString(),
            activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString());
        long position = Interlocked.Increment(ref _next) - 1;
        Volatile.Write(ref _spans[position % _spans.Length], span);
    }

    /// <summary>The kept summaries, newest first.</summary>
    internal IReadOnlyList<TelemetrySpan> Read()
    {
        long next = Interlocked.Read(ref _next);
        long first = Math.Max(0, next - _spans.Length);
        var result = new List<TelemetrySpan>((int)(next - first));
        for (long position = next - 1; position >= first; position--)
        {
            if (Volatile.Read(ref _spans[position % _spans.Length]) is { } span)
                result.Add(span);
        }
        return result;
    }
}
