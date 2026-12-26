using System.Buffers.Binary;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.PackedBkd.Internal;

/// <summary>
/// Provides bounded fixed-record temporary storage for spill construction. Sorting moves records
/// between up to 256 places at once, so the store keeps recently used blocks of the file in memory,
/// as many as the build budget allows.
/// </summary>
internal sealed class PackedBkdSpillRecordStore : IDisposable, IPackedBkdRecordSource
{
    // One block for each of the places that a radix pass writes to.
    private const int WantedBlocks = 256;
    private const int MaximumBlockBytes = 16 * 1024;
    private const int BlockBookkeepingBytes = 48;

    private readonly Stream _stream;
    private readonly PackedBkdConfig _config;
    private readonly PackedBkdBuildMemoryTracker _tracker;
    private readonly byte[] _left;
    private readonly byte[] _right;
    private readonly byte[] _swap;
    private readonly long _scratchBytes;
    private readonly int _recordsPerBlock;
    private readonly byte[] _blocks;
    private readonly int[] _blockInSlot;
    private readonly bool[] _changed;
    private readonly bool[] _recentlyUsed;
    private readonly Dictionary<int, int> _slotOfBlock;
    private int _hand;
    private int _lastBlock = -1;
    private int _lastSlot;
    private bool _disposed;

    internal PackedBkdSpillRecordStore(
        string path,
        int count,
        PackedBkdConfig config,
        PackedBkdBuildMemoryTracker tracker,
        long cacheBytes = 0)
    {
        _stream = FileOpenRetry.Open(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 1,
            FileOptions.RandomAccess);
        _config = config;
        _tracker = tracker;
        Count = count;
        _recordsPerBlock = (int)Math.Clamp(cacheBytes / WantedBlocks / config.RecordBytes, 1, MaximumBlockBytes / config.RecordBytes);
        int blockBytes = checked(_recordsPerBlock * config.RecordBytes);
        int blocksInFile = (int)(((long)count + _recordsPerBlock - 1) / _recordsPerBlock);
        int slots = (int)Math.Clamp(cacheBytes / (blockBytes + BlockBookkeepingBytes), 1, Math.Max(1, blocksInFile));
        _scratchBytes = checked((long)config.RecordBytes * 3 + (long)slots * (blockBytes + BlockBookkeepingBytes));
        bool scratchReserved = false;
        try
        {
            tracker.Reserve(_scratchBytes);
            scratchReserved = true;
            _left = new byte[config.RecordBytes];
            _right = new byte[config.RecordBytes];
            _swap = new byte[config.RecordBytes];
            _blocks = new byte[checked(slots * blockBytes)];
            _blockInSlot = new int[slots];
            Array.Fill(_blockInSlot, -1);
            _changed = new bool[slots];
            _recentlyUsed = new bool[slots];
            _slotOfBlock = new Dictionary<int, int>(slots);
            long expectedLength = checked((long)count * config.RecordBytes);
            if (_stream.Length != expectedLength)
                throw new InvalidDataException("The packed BKD spill record file has an invalid length.");
        }
        catch
        {
            _stream.Dispose();
            if (scratchReserved)
                tracker.Release(_scratchBytes);
            throw;
        }
    }

    public int Count { get; }

    public void Read(int index, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)index >= (uint)Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (destination.Length < _config.RecordBytes)
            throw new ArgumentException("The destination is shorter than one packed BKD record.", nameof(destination));
        Record(index, change: false).CopyTo(destination);
    }

    internal void ReadDimension(int index, int dimension, Span<byte> destination)
    {
        Read(index, _left);
        int offset = checked(dimension * _config.BytesPerDimension);
        _left.AsSpan(offset, _config.BytesPerDimension).CopyTo(destination);
    }

    internal void SelectRange(
        int start,
        int count,
        int target,
        int splitDimension,
        CancellationToken cancellationToken)
        => RadixSelectRange(start, count, target, splitDimension, keyByte: 0, cancellationToken);

    internal void SortRange(
        int start,
        int count,
        int splitDimension,
        CancellationToken cancellationToken)
        => RadixSortRange(start, count, splitDimension, keyByte: 0, cancellationToken);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stream.Dispose();
        _tracker.Release(_scratchBytes);
    }

    private void RadixSelectRange(
        int start,
        int count,
        int target,
        int splitDimension,
        int keyByte,
        CancellationToken cancellationToken)
    {
        int keyLength = checked(_config.PackedBytesLength + sizeof(int));
        if (count < 2 || keyByte >= keyLength)
            return;
        if (target < start || target >= start + count)
            throw new ArgumentOutOfRangeException(nameof(target));

        cancellationToken.ThrowIfCancellationRequested();
        Span<int> counts = stackalloc int[256];
        Span<int> starts = stackalloc int[256];
        Span<int> next = stackalloc int[256];
        BuildHistogram(start, count, splitDimension, keyByte, counts, cancellationToken);
        Partition(start, count, splitDimension, keyByte, counts, starts, next, cancellationToken);

        int bucket = 0;
        while (target >= starts[bucket] + counts[bucket])
            bucket++;
        if (counts[bucket] > 1)
            RadixSelectRange(starts[bucket], counts[bucket], target, splitDimension, keyByte + 1, cancellationToken);
    }

    private void RadixSortRange(
        int start,
        int count,
        int splitDimension,
        int keyByte,
        CancellationToken cancellationToken)
    {
        int keyLength = checked(_config.PackedBytesLength + sizeof(int));
        if (count < 2 || keyByte >= keyLength)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        Span<int> counts = stackalloc int[256];
        Span<int> starts = stackalloc int[256];
        Span<int> next = stackalloc int[256];
        BuildHistogram(start, count, splitDimension, keyByte, counts, cancellationToken);
        Partition(start, count, splitDimension, keyByte, counts, starts, next, cancellationToken);
        for (int bucket = 0; bucket < counts.Length; bucket++)
        {
            if (counts[bucket] > 1)
                RadixSortRange(starts[bucket], counts[bucket], splitDimension, keyByte + 1, cancellationToken);
        }
    }

    private void BuildHistogram(
        int start,
        int count,
        int splitDimension,
        int keyByte,
        Span<int> counts,
        CancellationToken cancellationToken)
    {
        counts.Clear();
        for (int i = 0; i < count; i++)
        {
            if ((i & 0x3ff) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            Read(start + i, _left);
            counts[PackedBkdBuilder.GetKeyByte(_left, _config, splitDimension, keyByte)]++;
        }
    }

    private void Partition(
        int start,
        int count,
        int splitDimension,
        int keyByte,
        ReadOnlySpan<int> counts,
        Span<int> starts,
        Span<int> next,
        CancellationToken cancellationToken)
    {
        int offset = start;
        for (int bucket = 0; bucket < counts.Length; bucket++)
        {
            starts[bucket] = offset;
            next[bucket] = offset;
            offset += counts[bucket];
        }

        for (int bucket = 0; bucket < counts.Length; bucket++)
        {
            int end = starts[bucket] + counts[bucket];
            while (next[bucket] < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int position = next[bucket];
                Read(position, _left);
                int recordBucket = PackedBkdBuilder.GetKeyByte(_left, _config, splitDimension, keyByte);
                if (recordBucket == bucket)
                {
                    next[bucket]++;
                    continue;
                }

                int target = next[recordBucket]++;
                Read(target, _right);
                _left.CopyTo(_swap, 0);
                Write(target, _swap);
                Write(position, _right);
            }
        }
    }

    private void Write(int index, ReadOnlySpan<byte> source)
        => source[.._config.RecordBytes].CopyTo(Record(index, change: true));

    /// <summary>A record in its cached block. It is valid until the next call.</summary>
    private Span<byte> Record(int index, bool change)
    {
        int block = Math.DivRem(index, _recordsPerBlock, out int inBlock);
        if (block != _lastBlock)
        {
            if (!_slotOfBlock.TryGetValue(block, out int slot))
                slot = LoadBlock(block);
            _recentlyUsed[slot] = true;
            _lastBlock = block;
            _lastSlot = slot;
        }

        if (change)
            _changed[_lastSlot] = true;
        return BlockInSlot(_lastSlot).Slice(inBlock * _config.RecordBytes, _config.RecordBytes);
    }

    private int LoadBlock(int block)
    {
        // The first slot that was not used since the hand passed it.
        while (_recentlyUsed[_hand])
        {
            _recentlyUsed[_hand] = false;
            _hand = (_hand + 1) % _blockInSlot.Length;
        }

        int slot = _hand;
        _hand = (_hand + 1) % _blockInSlot.Length;
        int old = _blockInSlot[slot];
        if (old >= 0)
        {
            if (_changed[slot])
            {
                _stream.Position = BlockOffset(old);
                _stream.Write(BlockInSlot(slot)[..BlockLength(old)]);
                _changed[slot] = false;
            }

            _slotOfBlock.Remove(old);
            _blockInSlot[slot] = -1;
            _lastBlock = -1;
        }

        _stream.Position = BlockOffset(block);
        _stream.ReadExactly(BlockInSlot(slot)[..BlockLength(block)]);
        _blockInSlot[slot] = block;
        _slotOfBlock[block] = slot;
        return slot;
    }

    private Span<byte> BlockInSlot(int slot)
    {
        int blockBytes = _recordsPerBlock * _config.RecordBytes;
        return _blocks.AsSpan(slot * blockBytes, blockBytes);
    }

    private long BlockOffset(int block) => (long)block * _recordsPerBlock * _config.RecordBytes;

    private int BlockLength(int block)
        => (int)Math.Min(_recordsPerBlock, Count - (long)block * _recordsPerBlock) * _config.RecordBytes;
}
