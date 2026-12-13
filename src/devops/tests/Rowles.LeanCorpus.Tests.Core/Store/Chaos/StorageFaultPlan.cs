using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Shared.Concurrency;

namespace Rowles.LeanCorpus.Tests.Core.Store;

internal enum StorageEffect { Fail, Deny, Sharing, Locked, DeletePending, PartialWrite, ShortRead, Delay, Block }

internal sealed record StorageRule(FileOperation Operation, StorageEffect Effect, string Suffix,
    int Occurrence = 1, int Bytes = 0, StoreCheckpoint? After = null);

internal sealed class StorageFaultPlan : IFileOperationObserver, IDisposable
{
    private readonly StorageRule[] _rules;
    private readonly int[] _counts;
    private readonly IDisposable _registration;
    private readonly HashSet<StoreCheckpoint> _reached = [];
    private readonly object _gate = new();
    private bool _disposed;
    internal DeterministicSchedule<FileOperation>? Schedule { get; set; }

    internal StorageFaultPlan(string root, params StorageRule[] rules)
    {
        var area = Path.GetFullPath(RepositoryTemporaryStorage.GetAreaRoot("chaos"));
        string relative = Path.GetRelativePath(area, Path.GetFullPath(root));
        if (relative is "." or ".." || Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Use an owned chaos subdirectory.", nameof(root));
        string current = area;
        foreach (string part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A chaos root cannot traverse a link.");
        }
        if (rules.Any(r => r.Occurrence < 1 || r.Bytes < 0))
            throw new ArgumentOutOfRangeException(nameof(rules));
        _rules = rules.ToArray();
        _counts = new int[rules.Length];
        _registration = FileOperationInterception.Register(root, this);
    }

    internal int HitCount(int index)
    {
        lock (_gate)
            return _counts[index];
    }

    internal void Reach(StoreCheckpoint checkpoint)
    {
        lock (_gate)
            _reached.Add(checkpoint);
    }

    public Stream Wrap(string path, FileStream stream) =>
        _rules.Any(r => r.Operation is FileOperation.Write or FileOperation.Read or FileOperation.Flush &&
            path.EndsWith(r.Suffix, StringComparison.Ordinal)) ? new FaultStream(this, path, stream) : stream;

    public void Before(FileOperation operation, string path) => Apply(operation, path);

    private StorageRule? Apply(FileOperation operation, string path)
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
                    rule.After is { } checkpoint && !_reached.Contains(checkpoint))
                    continue;
                if (++_counts[i] == rule.Occurrence)
                    match ??= rule;
            }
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
        public FileStream File => stream;
        public override bool CanRead => stream.CanRead;
        public override bool CanWrite => stream.CanWrite;
        public override bool CanSeek => stream.CanSeek;
        public override long Length => stream.Length;
        public override long Position { get => stream.Position; set => stream.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => stream.Seek(offset, origin);
        public override void SetLength(long value) => stream.SetLength(value);
        public override void Flush() { plan.Before(FileOperation.Flush, path); stream.Flush(); }
        public void FlushToDisk() { plan.Before(FileOperation.Flush, path); stream.Flush(true); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (plan.Apply(FileOperation.Read, path) is { Effect: StorageEffect.ShortRead } rule)
                buffer = buffer[..Math.Min(buffer.Length, Math.Max(1, rule.Bytes))];
            return stream.Read(buffer);
        }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (plan.Apply(FileOperation.Write, path) is { Effect: StorageEffect.PartialWrite } rule)
            {
                stream.Write(buffer[..Math.Min(rule.Bytes, buffer.Length)]);
                stream.Flush();
                throw new IOException("Injected partial write.");
            }
            stream.Write(buffer);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                stream.Dispose();
            base.Dispose(disposing);
        }
    }
}
