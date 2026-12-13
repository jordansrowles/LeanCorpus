using System.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

/// <summary>
/// The most recent span summaries, in fixed rings. A summary keeps the span's name, timing, status, error type and
/// index name only; other tags, which may hold query text or document values, are never read. Each collected source
/// has its own ring, with an equal share of the capacity, so a busy source cannot push another source's spans out.
/// </summary>
internal sealed class TelemetryTraceBuffer
{
    /// <summary>The span tag that names an index.</summary>
    internal const string IndexTag = "index";

    /// <summary>The span tag that names the failure.</summary>
    internal const string ErrorTypeTag = "error.type";

    /// <summary>How many ancestors are searched for an index name.</summary>
    private const int MaximumIndexAncestors = 8;

    private readonly Ring[] _rings;
    private readonly string[]? _sources;

    /// <summary>Creates one ring shared by every source.</summary>
    internal TelemetryTraceBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _rings = [new Ring(capacity)];
    }

    /// <summary>Creates one ring per source in <paramref name="sources"/>, splitting <paramref name="capacity"/> evenly.</summary>
    internal TelemetryTraceBuffer(int capacity, IReadOnlyList<string> sources)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfZero(sources.Count);
        _sources = [.. sources];
        int share = Math.Max(1, capacity / sources.Count);
        _rings = new Ring[sources.Count];
        for (int i = 0; i < _rings.Length; i++)
            _rings[i] = new Ring(share);
    }

    /// <summary>The number of summaries kept.</summary>
    internal int Count => _rings.Sum(static ring => ring.Count);

    /// <summary>Keeps a summary of a finished span.</summary>
    internal void Add(Activity activity)
    {
        Ring? ring = RingFor(activity.Source.Name);
        if (ring is null)
            return;
        ring.Add(new TelemetrySpan(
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
            IndexName(activity),
            activity.GetTagItem(ErrorTypeTag) as string,
            activity.TraceId.ToHexString(),
            activity.SpanId.ToHexString(),
            activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString(), activity.Source.Version));
    }

    /// <summary>The kept summaries, newest first.</summary>
    internal IReadOnlyList<TelemetrySpan> Read()
    {
        var result = new List<TelemetrySpan>();
        foreach (Ring ring in _rings)
            ring.ReadInto(result);
        if (_rings.Length > 1)
            result.Sort(static (left, right) => End(right).CompareTo(End(left)));
        return result;
    }

    private static DateTimeOffset End(TelemetrySpan span) => span.StartUtc.AddMilliseconds(span.DurationMilliseconds);

    /// <summary>
    /// The span's own index tag or, for an engine span, the nearest ancestor's: the engine does not know the index name,
    /// but the request span that caused it does.
    /// </summary>
    private static string? IndexName(Activity activity)
    {
        Activity? current = activity;
        for (int depth = 0; current is not null && depth <= MaximumIndexAncestors; depth++, current = current.Parent)
        {
            if (current.GetTagItem(IndexTag) is string name)
                return name;
        }
        return null;
    }

    private Ring? RingFor(string source)
    {
        if (_sources is null)
            return _rings[0];
        int index = Array.IndexOf(_sources, source);
        return index < 0 ? null : _rings[index];
    }

    /// <summary>
    /// A fixed ring of summaries. A slot records the position it was written for, so a reader never returns a slot
    /// from an earlier lap that a writer has reserved but not yet filled.
    /// </summary>
    private sealed class Ring(int capacity)
    {
        private readonly Slot?[] _slots = new Slot?[capacity];
        private long _next;

        internal int Count => (int)Math.Min(Interlocked.Read(ref _next), _slots.Length);

        internal void Add(TelemetrySpan span)
        {
            long position = Interlocked.Increment(ref _next) - 1;
            Volatile.Write(ref _slots[position % _slots.Length], new Slot(position, span));
        }

        internal void ReadInto(List<TelemetrySpan> result)
        {
            long next = Interlocked.Read(ref _next);
            long first = Math.Max(0, next - _slots.Length);
            for (long position = next - 1; position >= first; position--)
            {
                if (Volatile.Read(ref _slots[position % _slots.Length]) is { } slot && slot.Position == position)
                    result.Add(slot.Span);
            }
        }
    }

    private sealed record Slot(long Position, TelemetrySpan Span);
}
