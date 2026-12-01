using System.Diagnostics;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// A writer-owned, bounded ring of Store events (ADR055). It exists only when
/// <see cref="StoreTraceLevel.Checkpoints"/> or <see cref="StoreTraceLevel.Verbose"/> is configured;
/// otherwise no sink is passed and the Store pays nothing.
/// </summary>
internal sealed class StoreTrace : IStoreCheckpointSink
{
    internal const int Capacity = 512;

    private readonly Lock _lock = new();
    private readonly StoreTraceEvent[] _events = new StoreTraceEvent[Capacity];
    private int _next;
    private int _count;
    private long _dropped;

    internal StoreTrace(StoreTraceLevel level) => Level = level;

    internal StoreTraceLevel Level { get; }

    internal bool RecordsFiles => Level == StoreTraceLevel.Verbose;

    /// <summary>Records a flush, pack or merge checkpoint, which may arrive from any thread.</summary>
    public void Reach(StoreCheckpoint checkpoint)
        => Add(new StoreTraceEvent(DateTimeOffset.UtcNow, Operation: null, Generation: -1, checkpoint, FileName: null, Bytes: 0, Duration: TimeSpan.Zero));

    /// <summary>Appends a finished commit's checkpoints with their real times.</summary>
    internal void AddCommit(CommitOperation operation, int generation, DateTimeOffset startedAt, IReadOnlyList<StoreCheckpointRecord> checkpoints)
    {
        foreach (var record in checkpoints)
            Add(new StoreTraceEvent(startedAt + record.Offset, operation, generation, record.Checkpoint, FileName: null, Bytes: 0, Duration: TimeSpan.Zero));
    }

    /// <summary>Records one persisted data file. Only called at <see cref="StoreTraceLevel.Verbose"/>.</summary>
    internal void AddFilePersisted(CommitOperation operation, int generation, string fileName, long bytes, long elapsedTicks)
        => Add(new StoreTraceEvent(DateTimeOffset.UtcNow, operation, generation, Checkpoint: null, fileName, bytes,
            TimeSpan.FromSeconds(elapsedTicks / (double)Stopwatch.Frequency)));

    internal (StoreTraceEvent[] Events, long Dropped) Snapshot()
    {
        lock (_lock)
        {
            var events = new StoreTraceEvent[_count];
            int start = (_next - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
                events[i] = _events[(start + i) % Capacity];
            return (events, _dropped);
        }
    }

    private void Add(StoreTraceEvent entry)
    {
        lock (_lock)
        {
            _events[_next] = entry;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity)
                _count++;
            else
                _dropped++;
        }
    }
}
