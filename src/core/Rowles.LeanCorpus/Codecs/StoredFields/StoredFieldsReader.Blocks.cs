using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.StoredFields;

internal sealed partial class StoredFieldsReader
{
    /// <summary>Whether documents here are encoded as this version writes them, so that a merge can copy them as they are.</summary>
    internal bool HasCurrentEncoding => _formatVersion == CodecConstants.StoredFieldsVersion;

    /// <summary>Returns a document's encoded bytes. The memory stays valid after the block leaves the cache.</summary>
    internal ReadOnlyMemory<byte> ReadEncodedDocument(int docId)
    {
        var block = GetBlockForDocument(docId, out _, out int docInBlock);
        int length = GetDocumentSpan(block, docInBlock).Length;
        return block.Data.AsMemory(block.IntraOffsets[docInBlock], length);
    }

    /// <summary>Finds the block that starts with a document.</summary>
    internal bool TryFindBlockStartingAt(int docId, out int blockIndex, out int documentCount)
    {
        blockIndex = _blockDocStarts is null ? -1 : Array.BinarySearch(_blockDocStarts, docId);
        documentCount = blockIndex < 0 ? 0 : _blockDocCounts[blockIndex];
        return blockIndex >= 0;
    }

    /// <summary>Returns a block's length before compression.</summary>
    internal int GetBlockRawLength(int blockIndex)
    {
        long position = _blockOffsets[blockIndex] + sizeof(int);
        using var session = _fdtInput.BeginReadSession();
        return session.ReadInt32(ref position);
    }

    /// <summary>Writes a block as it is stored, without decompressing it.</summary>
    internal void CopyBlock(int blockIndex, ISequentialIndexOutput output)
    {
        long position = _blockOffsets[blockIndex];
        long end = blockIndex + 1 < _blockOffsets.Length ? _blockOffsets[blockIndex + 1] : _bodyEnd;
        using var session = _fdtInput.BeginReadSession();
        output.WriteBytes(session.BorrowSpan(checked((int)(end - position)), ref position));
    }

    private static ReadOnlySpan<byte> GetDocumentSpan(DecompressedBlock block, int docInBlock)
    {
        int start = block.IntraOffsets[docInBlock];
        int end = docInBlock + 1 < block.IntraOffsets.Length
            ? block.IntraOffsets[docInBlock + 1]
            : block.Data.Length;
        if (start < 0 || end < start || end > block.Data.Length)
            throw new InvalidDataException("Stored fields document offsets are outside the decompressed block.");

        return block.Data.AsSpan(start, checked(end - start));
    }

    /// <summary>Blocks decompressed since open; test observation for single-flight loading.</summary>
    internal int DecompressionCount => Volatile.Read(ref _decompressionCount);

    /// <summary>Decompressed bytes currently retained by the block cache.</summary>
    internal long CachedBytes
    {
        get
        {
            lock (_blockCacheLock)
                return _blockCache?.Bytes ?? 0;
        }
    }

    /// <summary>Blocks currently retained by the block cache.</summary>
    internal int CachedBlockCount => Volatile.Read(ref _blockCache)?.Blocks.Count ?? 0;

    /// <summary>Entries currently retained by the cache's eviction queue.</summary>
    internal int CacheOrderLength
    {
        get
        {
            lock (_blockCacheLock)
                return _blockCache?.Order.Count ?? 0;
        }
    }

    private void RemoveCachedBlock(int blockIndex, DecompressedBlock block)
    {
        lock (_blockCacheLock)
        {
            var cache = _blockCache;
            if (cache is null || !cache.Remove(blockIndex, block))
                return;

            // Corruption must release the queue's reference too. Rebuild the bounded FIFO
            // in place, preserving newer publications of the same block index.
            int entries = cache.Order.Count;
            for (int i = 0; i < entries; i++)
            {
                var entry = cache.Order.Dequeue();
                if (entry.BlockIndex != blockIndex || !ReferenceEquals(entry.Block, block))
                    cache.Order.Enqueue(entry);
            }
        }
    }

    private BlockCache GetOrCreateBlockCache()
    {
        var cache = Volatile.Read(ref _blockCache);
        if (cache is not null)
            return cache;
        Interlocked.CompareExchange(ref _blockCache, new BlockCache(), null);
        return _blockCache!;
    }

    private DecompressedBlock GetBlockForDocument(int docId, out int blockIndex, out int docInBlock)
    {
        if ((uint)docId >= (uint)_docCount)
            throw new ArgumentOutOfRangeException(nameof(docId), docId, $"docId must be in the range [0, {_docCount}).");

        if (_blockDocStarts is null)
        {
            blockIndex = docId / _blockSize;
            docInBlock = docId % _blockSize;
        }
        else
        {
            blockIndex = Array.BinarySearch(_blockDocStarts, docId);
            if (blockIndex < 0)
                blockIndex = ~blockIndex - 1;
            docInBlock = docId - _blockDocStarts[blockIndex];
        }

        return GetBlock(blockIndex);
    }

    private DecompressedBlock GetBlock(int blockIndex)
    {
        var cache = Volatile.Read(ref _blockCache);
        if (cache is not null && cache.Blocks.TryGetValue(blockIndex, out var cached))
            return cached;

        cache ??= GetOrCreateBlockCache();
        var pending = cache.Pending.GetOrAdd(
            blockIndex,
            static (index, reader) => new Lazy<DecompressedBlock>(
                () => reader.DecompressBlock(index), LazyThreadSafetyMode.ExecutionAndPublication),
            this);
        try
        {
            // A load that finished between the first lookup and GetOrAdd published before it
            // removed its pending entry, so the block is visible here.
            if (cache.Blocks.TryGetValue(blockIndex, out cached))
                return cached;
            return PublishBlock(cache, blockIndex, pending.Value);
        }
        finally
        {
            cache.Pending.TryRemove(new KeyValuePair<int, Lazy<DecompressedBlock>>(blockIndex, pending));
        }
    }

    private DecompressedBlock PublishBlock(BlockCache cache, int blockIndex, DecompressedBlock loaded)
    {
        if (loaded.CacheSize > MaxCachedBlockBytes || Volatile.Read(ref _disposeStarted) != 0)
            return loaded;

        lock (_blockCacheLock)
        {
            if (Volatile.Read(ref _disposeStarted) != 0)
                return loaded;
            if (cache.Blocks.TryGetValue(blockIndex, out var cached))
                return cached;

            cache.Blocks[blockIndex] = loaded;
            cache.Order.Enqueue((blockIndex, loaded));
            cache.Bytes += loaded.CacheSize;
            cache.Count++;
            while ((cache.Bytes > MaxCachedBytes || cache.Count > MaxCachedBlocks)
                && cache.Order.TryDequeue(out var oldest))
            {
                cache.Remove(oldest.BlockIndex, oldest.Block);
            }
        }

        return loaded;
    }

    private DecompressedBlock DecompressBlock(int blockIndex)
    {
        Interlocked.Increment(ref _decompressionCount);
        int docCount;
        int rawLength;
        int compLength;
        int[] intraOffsets;
        byte[]? compData = null;
        try
        {
            long position = _blockOffsets[blockIndex];
            using (var session = _fdtInput.BeginReadSession())
            {
                if (position > _bodyEnd - 3L * sizeof(int))
                    throw new InvalidDataException("Stored fields block header extends beyond the data body.");

                docCount = session.ReadInt32(ref position);
                rawLength = session.ReadInt32(ref position);
                compLength = session.ReadInt32(ref position);

                // Guard against corrupt or malicious block headers.
                if (docCount != _blockDocCounts[blockIndex])
                    throw new InvalidDataException(
                        $"Stored fields block has {docCount} documents but its validated count is {_blockDocCounts[blockIndex]}.");
                if (rawLength <= 0 || rawLength > MaxDecompressedBlockBytes)
                    throw new InvalidDataException($"Stored fields block rawLength {rawLength} exceeds maximum {MaxDecompressedBlockBytes}.");
                StoredFieldsBlockPolicy.ValidateEncodedLength(compLength, _formatVersion);
                if (_blockDocStarts is not null && rawLength > StoredFieldsBlockPolicy.TargetRawBytes && docCount != 1)
                    throw new InvalidDataException(
                        $"Stored fields block rawLength {rawLength} exceeds target {StoredFieldsBlockPolicy.TargetRawBytes} for {docCount} documents.");

                long blockEnd = checked(position + (long)docCount * sizeof(int) + compLength);
                long nextBlockOffset = blockIndex + 1 < _blockOffsets.Length
                    ? _blockOffsets[blockIndex + 1]
                    : _bodyEnd;
                if (blockEnd != nextBlockOffset)
                    throw new InvalidDataException("Stored fields block size does not match its indexed boundary.");

                intraOffsets = new int[docCount];
                for (int i = 0; i < docCount; i++)
                    intraOffsets[i] = session.ReadInt32(ref position);
                ValidateIntraOffsets(intraOffsets, rawLength);

                compData = ArrayPool<byte>.Shared.Rent(compLength);
                session.BorrowSpan(compLength, ref position).CopyTo(compData);
            }

            var rawData = StoredFieldCompression.Decompress(
                compData!, compLength, rawLength, _compressionCodec);
            if (rawData.Length != rawLength)
                throw new InvalidDataException(
                    $"Stored fields decompressor returned {rawData.Length} bytes; expected {rawLength} bytes.");
            return new DecompressedBlock(rawData, intraOffsets);
        }
        finally
        {
            if (compData is not null)
                ArrayPool<byte>.Shared.Return(compData);
        }
    }

    private static void ValidateIntraOffsets(ReadOnlySpan<int> intraOffsets, int rawLength)
    {
        if (intraOffsets.IsEmpty || intraOffsets[0] != 0)
            throw new InvalidDataException("The first stored fields document offset must be zero.");

        int previousOffset = -1;
        for (int i = 0; i < intraOffsets.Length; i++)
        {
            int offset = intraOffsets[i];
            if (offset < 0 || offset >= rawLength)
                throw new InvalidDataException(
                    $"Stored fields document offset {offset} is outside raw block length {rawLength}.");
            if (i > 0 && offset <= previousOffset)
                throw new InvalidDataException("Stored fields document offsets must be strictly increasing.");
            previousOffset = offset;
        }
    }

    private sealed record DecompressedBlock(byte[] Data, int[] IntraOffsets)
    {
        internal long CacheSize => Data.Length + (long)IntraOffsets.Length * sizeof(int);
    }

    private ref struct DocumentCursor
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _position;

        internal DocumentCursor(ReadOnlySpan<byte> data)
        {
            _data = data;
            _position = 0;
        }

        private int Remaining => _data.Length - _position;

        internal int ReadInt32()
        {
            if (Remaining < sizeof(int))
                throw new InvalidDataException("Stored fields document metadata extends beyond its document boundary.");
            int value = BinaryPrimitives.ReadInt32LittleEndian(_data[_position..]);
            _position += sizeof(int);
            return value;
        }

        internal int ReadCount(string description, int minimumRecordBytes)
        {
            int count = ReadInt32();
            if (count < 0 || count > Remaining / minimumRecordBytes)
                throw new InvalidDataException(
                    $"Stored fields {description} count {count} is invalid for {Remaining} remaining document bytes.");
            return count;
        }

        internal int ReadLength(string description)
        {
            int length = ReadInt32();
            if (length < 0 || length > Remaining)
                throw new InvalidDataException(
                    $"Stored fields {description} length {length} is outside the remaining {Remaining} document bytes.");
            return length;
        }

        internal byte ReadByte()
        {
            if (Remaining < sizeof(byte))
                throw new InvalidDataException("Stored fields document metadata extends beyond its document boundary.");
            return _data[_position++];
        }

        internal ReadOnlySpan<byte> ReadSpan(int count)
        {
            if (count < 0 || count > Remaining)
                throw new InvalidDataException(
                    $"Stored fields payload length {count} is outside the remaining {Remaining} document bytes.");
            ReadOnlySpan<byte> result = _data.Slice(_position, count);
            _position = checked(_position + count);
            return result;
        }

        internal void EnsureConsumed()
        {
            if (Remaining != 0)
                throw new InvalidDataException($"Stored fields document has {Remaining} unconsumed trailing bytes.");
        }
    }

    /// <summary>
    /// Decompressed blocks retained by one reader, with FIFO order and accounting. Mutated only
    /// under the reader's cache lock; <see cref="Blocks"/> is also read without it.
    /// </summary>
    private sealed class BlockCache
    {
        // Writes are serialised by the reader's lock, so one lock stripe suffices.
        internal readonly ConcurrentDictionary<int, DecompressedBlock> Blocks = new(1, MaxCachedBlocks + 1);
        internal readonly Queue<(int BlockIndex, DecompressedBlock Block)> Order = new(MaxCachedBlocks + 1);
        // Single-flight: concurrent misses on one block share a single decompression.
        internal readonly ConcurrentDictionary<int, Lazy<DecompressedBlock>> Pending = new(Environment.ProcessorCount, 7);
        internal long Bytes;
        internal int Count;

        internal bool Remove(int blockIndex, DecompressedBlock block)
        {
            if (!Blocks.TryRemove(new KeyValuePair<int, DecompressedBlock>(blockIndex, block)))
                return false;

            Bytes -= block.CacheSize;
            Count--;
            return true;
        }
    }
}
