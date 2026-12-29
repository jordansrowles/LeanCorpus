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
internal sealed partial class StoredFieldsReader : IDisposable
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

    // The cache holds at most 64 blocks and 16 MiB. Every segment has its own, and merging while documents
    // are added leaves a third of the segments: with 16 blocks each, results that used to stay in the cache
    // were decompressed again for every search. With no count cap, random reads over a large segment kept
    // up to 16 MiB of small blocks alive (#145).
    internal const int MaxCachedBlockBytes = 2 * 1024 * 1024;
    internal const int MaxCachedBytes = 16 * 1024 * 1024;
    internal const int MaxCachedBlocks = 64;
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;

        lock (_blockCacheLock)
            _blockCache = null;
        _fdtInput.Dispose();
        _fdtFrame.Dispose();
    }
}
