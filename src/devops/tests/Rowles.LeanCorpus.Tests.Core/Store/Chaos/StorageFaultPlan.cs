using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Shared.Chaos;
using Rowles.LeanCorpus.Tests.Shared.Concurrency;

namespace Rowles.LeanCorpus.Tests.Core.Store;

internal enum StorageEffect { Fail, Deny, Sharing, Locked, DeletePending, PartialWrite, ShortRead, Delay, Block, Shuffle, Corrupt, Truncate, Delete }

internal sealed record StorageRule(FileOperation Operation, StorageEffect Effect, string Suffix,
    int Occurrence = 1, int Bytes = 0, StoreCheckpoint? After = null, string? RelativePath = null,
    long? Start = null, long? End = null);

internal enum StorageProfile { WindowsContention, Antivirus, LowDisk, SlowStorage, Durability, Hostile }

internal sealed record StorageScenario(long? Budget, StorageRule[] Rules)
{
    internal ChaosIoPlan ToPlan() => new(Budget, Rules.Select(rule => new ChaosIoRule(
        rule.Operation.ToString(), rule.Effect.ToString(), rule.Suffix, rule.Occurrence, rule.Bytes,
        rule.After?.ToString(), rule.RelativePath?.Replace('\\', '/'), rule.Start, rule.End)).ToArray());

    /// <summary>Maps a validated replay plan back onto this adapter's vocabulary.</summary>
    internal static StorageScenario FromPlan(ChaosIoPlan plan) => new(plan.Budget, plan.Rules.Select(rule =>
        new StorageRule(
            Parse<FileOperation>(rule.Operation),
            Parse<StorageEffect>(rule.Effect),
            rule.Suffix,
            rule.Occurrence,
            rule.Bytes,
            rule.After is null ? null : Parse<StoreCheckpoint>(rule.After),
            rule.RelativePath,
            rule.Start,
            rule.End)).ToArray());

    private static T Parse<T>(string value) where T : struct, Enum =>
        Enum.TryParse(value, ignoreCase: false, out T parsed) && Enum.IsDefined(parsed) && !int.TryParse(value, out _)
            ? parsed
            : throw new InvalidDataException($"Unknown {typeof(T).Name} '{value}' in the replay.");

    internal static StorageScenario Create(StorageProfile profile, int seed, string suffix)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seed);
        return profile switch
        {
            StorageProfile.WindowsContention => new(null, [new(FileOperation.Open, StorageEffect.Sharing, suffix)]),
            StorageProfile.Antivirus => new(null, [new(FileOperation.Open, StorageEffect.Locked, suffix),
                new(FileOperation.Delete, StorageEffect.DeletePending, suffix)]),
            StorageProfile.LowDisk => new(1 + seed % 7, []),
            StorageProfile.SlowStorage => new(null, [new(FileOperation.Flush, StorageEffect.Delay, suffix, Bytes: 1 + seed % 4)]),
            StorageProfile.Durability => new(null, [new(FileOperation.SyncFile, StorageEffect.Fail, suffix)]),
            StorageProfile.Hostile => new(null, [new(FileOperation.Write, StorageEffect.Corrupt, suffix, Bytes: seed % 8),
                new(FileOperation.Enumerate, StorageEffect.Shuffle, "", Bytes: seed)]),
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };
    }
}

internal sealed class StorageFaultPlan : IFileOperationObserver, IDisposable
{
    private readonly ChaosTrace _trace = new();
    private readonly StorageRule[] _rules;
    internal string Trace { get { lock (_gate) return _trace.Snapshot(); } }
    private readonly int[] _counts;
    private readonly IDisposable _registration;
    private readonly HashSet<StoreCheckpoint> _reached = [];
    private readonly object _gate = new();
    private readonly string _root;
    private long? _remaining;
    private readonly long? _initialBudget;
    private bool _disposed;
    internal Exception? ObservationFailure { get; private set; }
    internal DurabilityOracle? Durability { get; }
    internal long? RemainingBytes => _remaining;
    internal int OpenStreams { get; private set; }
    internal DeterministicSchedule<FileOperation>? Schedule { get; set; }

    internal StorageFaultPlan(string root, params StorageRule[] rules)
        : this(root, null, null, rules) { }

    internal StorageFaultPlan(string root, long? byteBudget, DurabilityOracle? durability, params StorageRule[] rules)
    {
        _root = ChaosRoots.RequireOwned(root);
        ArgumentOutOfRangeException.ThrowIfNegative(byteBudget ?? 0);
        _remaining = byteBudget;
        _initialBudget = byteBudget;
        Durability = durability;
        if (rules.Length > 256 || rules.Any(r => r.Occurrence < 1 || r.Bytes < 0 ||
            !ChaosReplayEnvelope.IsContainedRelativePath(r.RelativePath)))
            throw new ArgumentOutOfRangeException(nameof(rules));
        _rules = rules.ToArray();
        _counts = new int[rules.Length];
        _registration = FileOperationInterception.Register(_root, this);
    }

    internal int HitCount(int index)
    {
        lock (_gate)
            return _counts[index];
    }

    internal void Reach(StoreCheckpoint checkpoint)
    {
        lock (_gate)
        {
            _reached.Add(checkpoint);
            _trace.Record(checkpoint.ToString());
        }
    }

    public Stream Wrap(string path, FileStream stream)
    {
        lock (_gate)
        {
            if (_disposed || (_remaining is null && Durability is null &&
                !_rules.Any(r => r.Operation is FileOperation.Write or FileOperation.Read or FileOperation.Flush &&
                    path.EndsWith(r.Suffix, StringComparison.Ordinal))))
                return stream;
            var wrapped = new FaultStream(this, path, stream);
            OpenStreams++;
            return wrapped;
        }
    }

    public IEnumerable<string> Enumerate(string path, IEnumerable<string> entries)
    {
        if (Apply(FileOperation.Enumerate, path) is not { Effect: StorageEffect.Shuffle } rule)
            return entries;
        string[] files = entries.Order(StringComparer.Ordinal).ToArray();
        // Decode a permutation number so replay is independent of the runtime's PRNG.
        int permutation = rule.Bytes;
        for (int count = files.Length; count > 1; count--)
        {
            int selected = permutation % count;
            permutation /= count;
            (files[count - 1], files[selected]) = (files[selected], files[count - 1]);
        }
        return files;
    }

    public void Completed(FileOperation operation, string path, string? source = null)
    {
        lock (_gate)
        {
            if (_disposed || Durability is null)
                return;
            // A completed rename must never be retried because an observer failed.
            try { Durability.Observe(operation, path, source); }
            catch (Exception error) { ObservationFailure ??= error; }
        }
    }

    public void ReportFailure(Exception exception)
    {
        lock (_gate)
        {
            ObservationFailure ??= exception;
            _trace.Record($"observer failure {exception.GetType().Name}", fault: true);
        }
    }

    /// <summary>Returns the frozen plan for a replay envelope.</summary>
    internal ChaosIoPlan ToPlan() => new StorageScenario(_initialBudget, _rules).ToPlan();

    internal string ResourceState()
    {
        lock (_gate)
            return $"open streams {OpenStreams}, remaining bytes {(_remaining is long value ? value : "unbounded")}, " +
                $"hits [{string.Join(", ", _counts)}], reached [{string.Join(", ", _reached.Order())}]";
    }

    private int Reserve(int requested)
    {
        lock (_gate)
        {
            if (_disposed || _remaining is not long remaining)
                return requested;
            int count = (int)Math.Min(remaining, requested);
            _remaining -= count;
            return count;
        }
    }

    public void Before(FileOperation operation, string path) => Apply(operation, path);

    private StorageRule? Apply(FileOperation operation, string path, long position = 0, int length = 0)
    {
        StorageRule? match = null;
        lock (_gate)
        {
            if (_disposed)
                return null;
            for (int i = 0; i < _rules.Length; i++)
            {
                var rule = _rules[i];
                if (operation != rule.Operation || !path.EndsWith(rule.Suffix, StringComparison.Ordinal) ||
                    rule.RelativePath is { } relative && Path.GetRelativePath(_root, path).Replace('\\', '/') != relative.Replace('\\', '/') ||
                    rule.Start is long start && position + length <= start ||
                    rule.End is long end && position >= end ||
                    rule.After is { } checkpoint && !_reached.Contains(checkpoint))
                    continue;
                if (++_counts[i] == rule.Occurrence)
                    match ??= rule;
            }
            if (match is not null || ChaosTrace.Verbose)
                _trace.Record($"{operation} {Path.GetRelativePath(_root, path)} {position}+{length} {match?.Effect}", match is not null);
        }

        switch (match?.Effect)
        {
            case StorageEffect.Fail: throw new IOException("Injected storage failure.");
            case StorageEffect.Deny: throw new UnauthorizedAccessException("Injected access denial.");
            case StorageEffect.Sharing: throw new IOException("Sharing violation.", unchecked((int)0x80070020));
            case StorageEffect.Locked: throw new IOException("Lock violation.", unchecked((int)0x80070021));
            case StorageEffect.DeletePending: throw new IOException("Delete pending.", unchecked((int)0x8007012F));
            case StorageEffect.Delay: Thread.Sleep(Math.Min(match.Bytes, 1000)); break;
            case StorageEffect.Block:
                (Schedule ?? throw new InvalidOperationException("Missing schedule.")).Hit(this, operation);
                break;
        }
        return match;
    }

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        _registration.Dispose();
    }

    private sealed class FaultStream(StorageFaultPlan plan, string path, FileStream stream) : Stream, IInterceptedFile
    {
        private bool _closed;
        private StorageRule? _afterWrite;
        private readonly MemoryStream? _shadow = plan.Durability is not null && stream.CanWrite && stream.Length == 0
            ? new MemoryStream() : null;
        public FileStream File => stream;
        public override bool CanRead => stream.CanRead;
        public override bool CanWrite => stream.CanWrite;
        public override bool CanSeek => stream.CanSeek;
        public override long Length => stream.Length;
        public override long Position { get => stream.Position; set => stream.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => stream.Seek(offset, origin);
        public override void SetLength(long value)
        {
            if (_shadow is not null && value > 1024 * 1024)
                throw new InvalidDataException("Oracle fixture exceeds the file budget.");
            stream.SetLength(value);
            _shadow?.SetLength(value);
        }
        public override void Flush() { plan.Before(FileOperation.Flush, path); stream.Flush(); }
        public void FlushToDisk()
        {
            plan.Before(FileOperation.Flush, path);
            stream.Flush(true);
            if (_shadow is not null)
                plan.Durability!.RecordFlush(path, _shadow.ToArray());
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (plan.Apply(FileOperation.Read, path, Position, buffer.Length) is { Effect: StorageEffect.ShortRead } rule)
                buffer = buffer[..Math.Min(buffer.Length, Math.Max(1, rule.Bytes))];
            return stream.Read(buffer);
        }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var rule = plan.Apply(FileOperation.Write, path, Position, buffer.Length);
            int requested = rule?.Effect == StorageEffect.PartialWrite ? Math.Min(rule.Bytes, buffer.Length) : buffer.Length;
            int count = plan.Reserve(requested);
            if (_shadow is not null)
            {
                if (Position + count > 1024 * 1024)
                    throw new InvalidDataException("Oracle fixture exceeds the file budget.");
                _shadow.Position = Position;
                _shadow.Write(buffer[..count]);
            }
            stream.Write(buffer[..count]);
            plan.Completed(FileOperation.Write, path);
            if (rule?.Effect is StorageEffect.Truncate or StorageEffect.Corrupt or StorageEffect.Delete)
                _afterWrite = rule;
            if (count < buffer.Length || rule?.Effect == StorageEffect.PartialWrite)
            {
                stream.Flush();
                throw new IOException("Injected partial write.");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed)
            {
                _closed = true;
                try { stream.Dispose(); }
                finally { _shadow?.Dispose(); lock (plan._gate) plan.OpenStreams--; }
                lock (plan._gate)
                if (_afterWrite is { } rule && !plan._disposed && FileOperationInterception.Resolve(path) == plan)
                {
                    if (rule.Effect == StorageEffect.Delete)
                        System.IO.File.Delete(path);
                    else
                    {
                        using var file = System.IO.File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                        if (rule.Effect == StorageEffect.Truncate)
                            file.SetLength(Math.Min(file.Length, rule.Bytes));
                        else if (rule.Bytes < file.Length)
                        {
                            file.Position = rule.Bytes;
                            int value = file.ReadByte();
                            file.Position = rule.Bytes;
                            file.WriteByte((byte)(value ^ 1));
                        }
                    }
                }
            }
            base.Dispose(disposing);
        }
    }
}
