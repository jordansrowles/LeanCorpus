namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Tracing;

/// <summary>
/// A bounded trace. Ordinary entries are evicted after <see cref="RecentCapacity"/> entries;
/// fault entries are never evicted, and at most <see cref="FaultCapacity"/> are kept.
/// Callers synchronise access.
/// </summary>
internal sealed class ChaosTrace
{
    internal const int RecentCapacity = 64;
    internal const int FaultCapacity = 256;
    private readonly Queue<(long Sequence, string Entry)> _recent = new();
    private readonly List<(long Sequence, string Entry)> _faults = [];
    private long _sequence;
    private long _droppedFaults;

    /// <summary>True when <c>LEANCORPUS_DIAGNOSTICS</c> asks for ordinary operations to be traced.</summary>
    internal static bool Verbose => string.Equals(Environment.GetEnvironmentVariable("LEANCORPUS_DIAGNOSTICS"),
        "true", StringComparison.OrdinalIgnoreCase);

    internal void Record(string entry, bool fault = false)
    {
        var item = (++_sequence, entry);
        if (fault)
        {
            if (_faults.Count < FaultCapacity)
                _faults.Add(item);
            else
                _droppedFaults++;
            return;
        }
        if (_recent.Count == RecentCapacity)
            _recent.Dequeue();
        _recent.Enqueue(item);
    }

    internal string Snapshot()
    {
        var lines = _recent.Concat(_faults).OrderBy(item => item.Sequence).Select(item => $"{item.Sequence} {item.Entry}");
        return _droppedFaults == 0
            ? string.Join(Environment.NewLine, lines)
            : string.Join(Environment.NewLine, lines.Append($"{_droppedFaults} later faults omitted"));
    }
}
