using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.StoredFields;

/// <summary>
/// Reads stored fields (.fdt) with registered block compression and multi-valued field support.
/// Paired with <see cref="StoredFieldsWriter"/>.
/// </summary>
internal sealed class StoredFieldsReader : IDisposable
{
    private readonly IndexInput _fdtInput;
    private readonly int _blockSize;
    private readonly int _docCount;
    private readonly int _formatVersion;
    private readonly string[] _fieldNames;
    private HashSet<string>? _knownFieldNames;
    private readonly ConcurrentDictionary<string, int[]> _absentDocuments = new(1, 3, StringComparer.Ordinal);
    private readonly long[] _blockOffsets;
    private readonly int[] _blockDocCounts;
    private readonly int[]? _blockDocStarts;
    private readonly FieldCompressionPolicy _compression;
    private readonly IFieldCompressionCodec _compressionCodec;
    private readonly long _bodyEnd;
    private readonly IDisposable _fdtFrame;

    // The cache holds at most 16 blocks and 16 MiB. Eight blocks evicted cyclic working sets of small
    // blocks long before the byte budget was reached (#145); with no count cap, random reads over
    // a large segment kept up to 16 MiB of blocks alive long enough to reach generation 1.
    internal const int MaxCachedBlockBytes = 2 * 1024 * 1024;
    internal const int MaxCachedBytes = 16 * 1024 * 1024;
    internal const int MaxCachedBlocks = 16;
    internal const int MaxRememberedFields = 16;
    private const int MaxInitialFieldCapacity = 16;
    private const int MaxInitialValueCapacity = 8;
    // Hits read the cache's Blocks without locking. Insertion, FIFO eviction and accounting hold
    // _blockCacheLock. A block in Order that is no longer cached is skipped on eviction. The cache
    // is created on the first miss, so a reader whose stored fields are never read allocates none.
    private readonly Lock _blockCacheLock = new();
    private BlockCache? _blockCache;
    private int _decompressionCount;
    private int _disposeStarted;

    /// <summary>Maximum decompressed byte size for a single stored fields block (256 MB).</summary>
    internal const int MaxDecompressedBlockBytes = StoredFieldsBlockPolicy.MaximumRawBytes;

    private StoredFieldsReader(
        IndexInput fdtInput,
        int blockSize,
        int docCount,
        int formatVersion,
        string[] fieldNames,
        long[] blockOffsets,
        int[] blockDocCounts,
        int[]? blockDocStarts,
        FieldCompressionPolicy compression,
        IFieldCompressionCodec compressionCodec,
        long bodyEnd,
        IDisposable fdtFrame)
    {
        if (!StoredFieldsBlockPolicy.IsValidMaximumDocumentCount(blockSize))
            throw new InvalidDataException(
                $"Stored fields block size {blockSize} is out of range [1, {StoredFieldsBlockPolicy.MaximumDocumentCount}].");

        _fdtInput = fdtInput;
        _blockSize = blockSize;
        _docCount = docCount;
        _formatVersion = formatVersion;
        _fieldNames = fieldNames;
        _blockOffsets = blockOffsets;
        _blockDocCounts = blockDocCounts;
        _blockDocStarts = blockDocStarts;
        _compression = compression;
        _compressionCodec = compressionCodec;
        _bodyEnd = bodyEnd;
        _fdtFrame = fdtFrame;
    }

    /// <summary>Number of documents indexed in this stored-fields file.</summary>
    internal int DocCount => _docCount;

    /// <summary>Estimated bytes held in memory: block metadata, cached decompressed blocks and which documents lack a field.</summary>
    internal long HeldBytes => _blockOffsets.LongLength * sizeof(long)
        + _absentDocuments.Sum(static known => known.Value.LongLength * sizeof(int))
        + (_blockDocCounts.LongLength + (_blockDocStarts?.LongLength ?? 0)) * sizeof(int)
        + (Volatile.Read(ref _blockCache) is { } cache ? Volatile.Read(ref cache.Bytes) : 0);

    /// <summary>How many fields have their missing documents remembered.</summary>
    internal int RememberedFields => _absentDocuments.Count;

    /// <summary>Compression policy used for the blocks in this file.</summary>
    internal FieldCompressionPolicy Compression => _compression;

    /// <summary>Number of blocks in this file.</summary>
    internal int BlockCount => _blockOffsets.Length;

    /// <summary>Documents per block in this file.</summary>
    internal int BlockSize => _blockSize;

    public static StoredFieldsReader Open(string fdtPath, string fdxPath, CodecCatalog? catalog = null)
        => OpenPaths(fdtPath, fdxPath, requireMatchingVersions: true, catalog);

    internal static StoredFieldsReader OpenForMigration(
        string fdtPath,
        string fdxPath,
        CodecCatalog? catalog = null)
        => OpenPaths(fdtPath, fdxPath, requireMatchingVersions: false, catalog);

    private static StoredFieldsReader OpenPaths(
        string fdtPath,
        string fdxPath,
        bool requireMatchingVersions,
        CodecCatalog? catalog)
    {
        var fdtInput = new IndexInput(fdtPath);
        try
        {
            return Open(fdtInput, new IndexInput(fdxPath), requireMatchingVersions, catalog);
        }
        catch
        {
            fdtInput.Dispose();
            throw;
        }
    }

    internal static StoredFieldsReader Open(
        IndexInput fdtInput,
        IndexInput fdxInput,
        CodecCatalog? catalog = null)
        => Open(fdtInput, fdxInput, requireMatchingVersions: true, catalog);

    private static StoredFieldsReader Open(
        IndexInput fdtInput,
        IndexInput fdxInput,
        bool requireMatchingVersions,
        CodecCatalog? catalog)
    {
        CompressionCodecRegistry.MarkIndexOpened();
        catalog ??= CodecCatalog.Default;
        StoredFieldsReadFrame? fdtFrame = null;
        try
        {
            int fdxVersion;
            int fdxBlockSize;
            int docCount;
            string[] fieldNames;
            long[] blockOffsets;
            using (fdxInput)
            using (var fdxFrame = StoredFieldsCodecFiles.OpenIndex(fdxInput))
            {
                fdxVersion = fdxFrame.Version;
                fdxBlockSize = fdxInput.ReadInt32();
                docCount = fdxInput.ReadInt32();
                fieldNames = fdxFrame.Version >= 5
                    ? StoredFieldsBlockEncoder.ReadFieldNameTable(fdxInput, fdxFrame.BodyEnd)
                    : [];
                int blockCount = fdxInput.ReadInt32();

                if (docCount < 0)
                    throw new InvalidDataException($"Stored fields index declares a negative document count {docCount}.");
                if (blockCount < 0 || blockCount > docCount)
                    throw new InvalidDataException($"Stored fields index block count {blockCount} is invalid for {docCount} documents.");
                long offsetsEnd = checked(fdxInput.Position + (long)blockCount * sizeof(long));
                if (offsetsEnd != fdxFrame.BodyEnd)
                    throw new InvalidDataException("Stored fields index length does not match its declared block count.");

                blockOffsets = new long[blockCount];
                for (int i = 0; i < blockCount; i++)
                    blockOffsets[i] = fdxInput.ReadInt64();
            }

            fdtFrame = StoredFieldsCodecFiles.OpenData(fdtInput);
            int fdtBlockSize = fdtInput.ReadInt32();
            ValidateMatchingHeaders(".fdt", ".fdx", fdtFrame.Version, fdxVersion, fdtBlockSize, fdxBlockSize, requireMatchingVersions);
            if (fdtFrame.Version >= 5 && fdxVersion < 5)
                throw new InvalidDataException("Stored fields v5 data requires a v5 index field-name table.");
            if (!StoredFieldsBlockPolicy.IsValidMaximumDocumentCount(fdtBlockSize))
                throw new InvalidDataException(
                    $"Stored fields block size {fdtBlockSize} is out of range [1, {StoredFieldsBlockPolicy.MaximumDocumentCount}].");
            byte compressionPolicyByte = fdtInput.ReadByte();
            var compression = (FieldCompressionPolicy)compressionPolicyByte;
            IFieldCompressionCodec compressionCodec;
            try
            {
                compressionCodec = catalog.GetCompressionCodec(compressionPolicyByte);
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidDataException(
                    $"Stored fields compression policy byte {compressionPolicyByte} is not registered in the codec catalogue.",
                    exception);
            }
            long firstBlockPosition = fdtInput.Position;
            long previousOffset = -1;
            foreach (long offset in blockOffsets)
            {
                if (offset < firstBlockPosition || offset >= fdtFrame.BodyEnd)
                    throw new InvalidDataException($"Stored fields block offset {offset} is outside the data body.");
                if (offset <= previousOffset)
                    throw new InvalidDataException("Stored fields block offsets must be strictly increasing.");
                previousOffset = offset;
            }

            bool variableBlockCounts = fdtFrame.Version >= 4;
            if (!variableBlockCounts)
            {
                int expectedBlockCount = docCount == 0 ? 0 : checked((docCount + fdtBlockSize - 1) / fdtBlockSize);
                if (blockOffsets.Length != expectedBlockCount)
                    throw new InvalidDataException($"Stored fields index declares {blockOffsets.Length} blocks, but {expectedBlockCount} are required for {docCount} documents.");
            }

            var (blockDocCounts, blockDocStarts) = ReadBlockDocumentCounts(
                fdtInput,
                blockOffsets,
                fdtFrame.BodyEnd,
                firstBlockPosition,
                fdtBlockSize,
                docCount,
                variableBlockCounts,
                fdtFrame.Version);

            var result = new StoredFieldsReader(
                fdtInput,
                fdtBlockSize,
                docCount,
                fdtFrame.Version,
                fieldNames,
                blockOffsets,
                blockDocCounts,
                blockDocStarts,
                compression,
                compressionCodec,
                fdtFrame.BodyEnd,
                fdtFrame);
            fdtFrame = null;
            return result;
        }
        catch
        {
            fdtFrame?.Dispose();
            fdtInput.Dispose();
            fdxInput.Dispose();
            throw;
        }
    }

    private static (int[] BlockDocCounts, int[]? BlockDocStarts) ReadBlockDocumentCounts(
        IndexInput input,
        long[] blockOffsets,
        long bodyEnd,
        long firstBlockPosition,
        int maximumDocumentCount,
        int totalDocumentCount,
        bool variableBlockCounts,
        int formatVersion)
    {
        var blockDocCounts = new int[blockOffsets.Length];
        int[]? blockDocStarts = variableBlockCounts ? new int[blockOffsets.Length] : null;
        int documentsRead = 0;

        using var session = input.BeginReadSession();
        for (int blockIndex = 0; blockIndex < blockOffsets.Length; blockIndex++)
        {
            long position = blockOffsets[blockIndex];
            if (position < firstBlockPosition || position > bodyEnd - 3L * sizeof(int))
                throw new InvalidDataException("Stored fields block header extends beyond the data body.");

            int blockDocCount = session.ReadInt32(ref position);
            int rawLength = session.ReadInt32(ref position);
            int compLength = session.ReadInt32(ref position);

            int expectedCount = variableBlockCounts
                ? maximumDocumentCount
                : Math.Min(maximumDocumentCount, totalDocumentCount - documentsRead);
            if (blockDocCount <= 0 ||
                (variableBlockCounts ? blockDocCount > expectedCount : blockDocCount != expectedCount) ||
                blockDocCount > totalDocumentCount - documentsRead)
                throw new InvalidDataException(
                    $"Stored fields block has {blockDocCount} documents but its allowed count is {expectedCount}.");
            if (rawLength <= 0 || rawLength > StoredFieldsBlockPolicy.MaximumRawBytes)
                throw new InvalidDataException(
                    $"Stored fields block rawLength {rawLength} exceeds maximum {StoredFieldsBlockPolicy.MaximumRawBytes}.");
            StoredFieldsBlockPolicy.ValidateEncodedLength(compLength, formatVersion);
            if (variableBlockCounts && rawLength > StoredFieldsBlockPolicy.TargetRawBytes && blockDocCount != 1)
                throw new InvalidDataException(
                    $"Stored fields block rawLength {rawLength} exceeds target {StoredFieldsBlockPolicy.TargetRawBytes} for {blockDocCount} documents.");

            long blockEnd = checked(position + (long)blockDocCount * sizeof(int) + compLength);
            long nextBlockOffset = blockIndex + 1 < blockOffsets.Length ? blockOffsets[blockIndex + 1] : bodyEnd;
            if (blockEnd != nextBlockOffset)
                throw new InvalidDataException("Stored fields block size does not match its indexed boundary.");

            blockDocCounts[blockIndex] = blockDocCount;
            if (blockDocStarts is not null)
                blockDocStarts[blockIndex] = documentsRead;
            documentsRead = checked(documentsRead + blockDocCount);
        }

        if (documentsRead != totalDocumentCount)
            throw new InvalidDataException(
                $"Stored fields blocks contain {documentsRead} documents, but the index declares {totalDocumentCount}.");

        return (blockDocCounts, blockDocStarts);
    }

    private static void ValidateMatchingHeaders(
        string fdtPath,
        string fdxPath,
        int fdtVersion,
        int fdxVersion,
        int fdtBlockSize,
        int fdxBlockSize,
        bool requireMatchingVersions)
    {
        if (requireMatchingVersions && fdtVersion != fdxVersion)
        {
            throw new InvalidDataException(
                $"Mismatched stored fields versions between '{fdtPath}' and '{fdxPath}'.");
        }

        if (fdtBlockSize != fdxBlockSize)
        {
            throw new InvalidDataException(
                $"Mismatched stored fields block sizes between '{fdtPath}' and '{fdxPath}'.");
        }
    }

    public Dictionary<string, List<string>> ReadDocument(int docId)
    {
        var values = ReadDocumentValues(docId);
        var result = new Dictionary<string, List<string>>(values.Count, StringComparer.Ordinal);
        foreach (var (name, entries) in values)
        {
            var strings = new List<string>(entries.Count);
            foreach (var entry in entries)
            {
                if (entry.IsBinary)
                    continue;

                if (entry.IsLong)
                {
                    strings.Add(entry.LongValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                else if (entry.StringValue is not null)
                {
                    strings.Add(entry.StringValue);
                }
            }

            if (strings.Count > 0)
                result[name] = strings;
        }

        return result;
    }

    internal Dictionary<string, List<StoredFieldValue>> ReadDocumentValues(int docId)
    {
        return ReadDocumentValues(docId, null);
    }

    internal Dictionary<string, List<StoredFieldValue>> ReadDocumentValues(int docId, ISet<string>? fieldsToLoad)
    {
        var block = GetBlockForDocument(docId, out int blockIndex, out int docInBlock);
        try
        {
            return ParseDocument(
                GetDocumentSpan(block, docInBlock), fieldsToLoad, fieldToFind: null,
                _formatVersion, _fieldNames, out _)!;
        }
        catch (InvalidDataException)
        {
            RemoveCachedBlock(blockIndex, block);
            throw;
        }
    }

    /// <summary>Whether a document can have the field: false when this segment never stores a field of that name.</summary>
    private bool CanHaveField(string field)
    {
        // Older formats write the name in each document.
        if (_formatVersion < 5)
            return true;
        return (_knownFieldNames ??= new HashSet<string>(_fieldNames, StringComparer.Ordinal)).Contains(field);
    }

    /// <summary>
    /// One bit for each document that is known not to have the field. A sort on a field that many documents lack asks
    /// every time, and to find out, the document has to be decompressed. Null when enough fields are remembered already.
    /// </summary>
    private int[]? AbsentDocuments(string field)
    {
        if (_absentDocuments.TryGetValue(field, out var bits))
            return bits;
        // Threads that arrive together can pass the limit by a few fields.
        return _absentDocuments.Count < MaxRememberedFields
            ? _absentDocuments.GetOrAdd(field, static (_, words) => new int[words], (_docCount + 31) >> 5)
            : null;
    }

    internal bool HasField(int docId, string field)
    {
        if (!CanHaveField(field))
            return false;

        int[]? absent = AbsentDocuments(field);
        int bit = 1 << (docId & 31);
        if (absent is not null && (uint)docId < (uint)_docCount && (Volatile.Read(ref absent[docId >> 5]) & bit) != 0)
            return false;

        var block = GetBlockForDocument(docId, out int blockIndex, out int docInBlock);
        try
        {
            _ = ParseDocument(
                GetDocumentSpan(block, docInBlock), fieldsToLoad: null, fieldToFind: field,
                _formatVersion, _fieldNames, out bool hasField);
            if (!hasField && absent is not null)
                Interlocked.Or(ref absent[docId >> 5], bit);
            return hasField;
        }
        catch (InvalidDataException)
        {
            RemoveCachedBlock(blockIndex, block);
            throw;
        }
    }

    private static Dictionary<string, List<StoredFieldValue>>? ParseDocument(
        ReadOnlySpan<byte> document,
        ISet<string>? fieldsToLoad,
        string? fieldToFind,
        int formatVersion,
        string[] fieldNames,
        out bool hasField)
    {
        var cursor = new DocumentCursor(document);
        int fieldCount = cursor.ReadCount("field", minimumRecordBytes: 2 * sizeof(int));
        var fields = fieldToFind is null
            ? new Dictionary<string, List<StoredFieldValue>>(Math.Min(fieldCount, MaxInitialFieldCapacity), StringComparer.Ordinal)
            : null;
        hasField = false;

        for (int i = 0; i < fieldCount; i++)
        {
            string name;
            if (formatVersion >= 5)
            {
                int fieldId = cursor.ReadInt32();
                if ((uint)fieldId >= (uint)fieldNames.Length)
                    throw new InvalidDataException(
                        $"Stored fields document field ID {fieldId} is outside the {fieldNames.Length}-entry name table.");
                name = fieldNames[fieldId];
            }
            else
            {
                int nameLength = cursor.ReadLength("field name");
                name = Encoding.UTF8.GetString(cursor.ReadSpan(nameLength));
            }

            int valueCount = cursor.ReadCount("value", minimumRecordBytes: sizeof(byte) + sizeof(int));
            bool materialiseValues = fields is not null && (fieldsToLoad is null || fieldsToLoad.Contains(name));
            if (fieldToFind is not null && valueCount > 0 && string.Equals(name, fieldToFind, StringComparison.Ordinal))
                hasField = true;

            var values = materialiseValues
                ? new List<StoredFieldValue>(Math.Min(valueCount, MaxInitialValueCapacity))
                : null;
            for (int valueIndex = 0; valueIndex < valueCount; valueIndex++)
            {
                var kind = (StoredFieldValueKind)cursor.ReadByte();
                if (!Enum.IsDefined(kind))
                    throw new InvalidDataException($"Stored fields document contains unsupported value kind {(byte)kind}.");

                int valueLength = cursor.ReadLength("value");
                if (kind == StoredFieldValueKind.Long && valueLength != sizeof(long))
                    throw new InvalidDataException(
                        $"Stored fields Long value length {valueLength} is invalid; expected {sizeof(long)} bytes.");

                ReadOnlySpan<byte> payload = cursor.ReadSpan(valueLength);
                if (values is null)
                    continue;

                StoredFieldValue value = kind switch
                {
                    StoredFieldValueKind.String => StoredFieldValue.FromString(Encoding.UTF8.GetString(payload)),
                    StoredFieldValueKind.Binary => StoredFieldValue.FromBinary(payload),
                    StoredFieldValueKind.Long => StoredFieldValue.FromLong(BinaryPrimitives.ReadInt64LittleEndian(payload)),
                    _ => throw new InvalidDataException($"Stored fields document contains unsupported value kind {(byte)kind}.")
                };
                values.Add(value);
            }

            if (values is not null && !fields!.TryAdd(name, values))
            {
                // Each field is written once, with all its values. Older formats are read as they always were.
                if (formatVersion >= 5)
                    throw new InvalidDataException($"Stored fields document contains field '{name}' more than once.");
                fields[name] = values;
            }
        }

        cursor.EnsureConsumed();
        return fields;
    }

    /// <summary>The names of the stored fields, in the order of their numbers. Empty before format 5.</summary>
    internal ReadOnlySpan<string> FieldNames => _fieldNames;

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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;

        lock (_blockCacheLock)
            _blockCache = null;
        _fdtInput.Dispose();
        _fdtFrame.Dispose();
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
