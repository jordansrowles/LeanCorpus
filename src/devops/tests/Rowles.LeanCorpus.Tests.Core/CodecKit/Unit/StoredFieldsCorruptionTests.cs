using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class StoredFieldsCorruptionTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public StoredFieldsCorruptionTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData(335544321, "exceeds maximum 335544320")]
    [InlineData(268435457, "indexed boundary")]
    public void Open_RejectsEncodedLengthBeforeReadingPayload(int encodedLength, string message)
    {
        string path = CreateIndex([CreateStringDocument("corrupt")], blockSize: 1);
        long blockOffset = ReadBlockOffsets(path + ".fdx")[0];
        WriteInt32(path + ".fdt", blockOffset + 2 * sizeof(int), encodedLength);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<InvalidDataException>(() => StoredFieldsReader.Open(path + ".fdt", path + ".fdx"));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4_000_000);

        string validPath = CreateIndex([CreateStringDocument("valid")], blockSize: 1);
        using var reader = StoredFieldsReader.Open(validPath + ".fdt", validPath + ".fdx");
        Assert.Equal("valid", reader.ReadDocumentValues(0)["id"][0].StringValue);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Open_HistoricalEncodedLengthRetains256MiBCeiling(int version)
    {
        string path = Path.Combine(_fixture.Path, $"stored-historical-length-{Guid.NewGuid():N}");
        long blockOffset = 0;
        CodecFileWriter.WriteAtomically(path + ".fdt", StoredFieldsCodecFiles.Data.FormatId, version,
            durable: false, output =>
            {
                output.WriteInt32(1);
                output.WriteByte((byte)FieldCompressionPolicy.None);
                blockOffset = output.Position;
                output.WriteInt32(1);
                output.WriteInt32(sizeof(int));
                output.WriteInt32(StoredFieldsBlockPolicy.MaximumRawBytes + 1);
                output.WriteInt32(0);
                output.WriteByte(0);
            });
        CodecFileWriter.WriteAtomically(path + ".fdx", StoredFieldsCodecFiles.Index.FormatId, version,
            durable: false, output =>
            {
                output.WriteInt32(1);
                output.WriteInt32(1);
                output.WriteInt32(1);
                output.WriteInt64(blockOffset);
            });

        var error = Assert.Throws<InvalidDataException>(() => StoredFieldsReader.Open(path + ".fdt", path + ".fdx"));
        Assert.Contains("exceeds maximum 268435456", error.Message, StringComparison.Ordinal);
        Assert.True(new FileInfo(path + ".fdt").Length < 1024);
    }

    [Theory]
    [InlineData(335544321, "exceeds maximum 335544320")]
    [InlineData(268435457, "indexed boundary")]
    public void Read_RejectsChangedEncodedLengthAndKeepsOtherBlockReadable(int encodedLength, string message)
    {
        string path = CreateIndex([CreateStringDocument("corrupt"), CreateStringDocument("valid")], blockSize: 1);
        long blockOffset = ReadBlockOffsets(path + ".fdx")[0];
        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");
        WriteInt32(path + ".fdt", blockOffset + 2 * sizeof(int), encodedLength);

        var error = Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal("valid", reader.ReadDocumentValues(1)["id"][0].StringValue);
    }

    [Fact(DisplayName = "Stored Fields: unknown value kind is corruption and another block remains readable")]
    public void ReadDocumentValues_RejectsUnknownValueKindAndKeepsReaderUsable()
    {
        string path = CreateIndex([CreateStringDocument("first"), CreateStringDocument("second")], blockSize: 1);
        long[] blockOffsets = ReadBlockOffsets(path + ".fdx");
        long rawDataOffset = ReadRawDataOffset(path + ".fdt", blockOffsets[0]);
        WriteByte(path + ".fdt", rawDataOffset + ValueKindOffset(), byte.MaxValue);

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");

        Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0));
        Assert.Equal("second", reader.ReadDocumentValues(1)["id"][0].StringValue);
    }

    [Theory(DisplayName = "Stored Fields: Repeated Corrupt Reads Do Not Retain Eviction Queue Entries")]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedCorruptReads_DoNotRetainEvictionQueueEntries(bool hasField)
    {
        string path = CreateIndex([CreateStringDocument("corrupt"), CreateStringDocument("valid")], blockSize: 1);
        long blockOffset = ReadBlockOffsets(path + ".fdx")[0];
        long rawDataOffset = ReadRawDataOffset(path + ".fdt", blockOffset);
        WriteByte(path + ".fdt", rawDataOffset + ValueKindOffset(), byte.MaxValue);

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");
        Assert.Equal(0, reader.CacheOrderLength);
        Assert.Equal("valid", reader.ReadDocumentValues(1)["id"][0].StringValue);
        long validBytes = reader.CachedBytes;

        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (hasField)
                Assert.Throws<InvalidDataException>(() => reader.HasField(0, "id"));
            else
                Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0));
        }

        Assert.True(reader.CacheOrderLength <= StoredFieldsReader.MaxCachedBlocks,
            $"Cache eviction queue retained {reader.CacheOrderLength} entries after corrupt reads.");
        Assert.Equal(1, reader.CacheOrderLength);
        Assert.Equal(1, reader.CachedBlockCount);
        Assert.Equal(validBytes, reader.CachedBytes);
        Assert.Equal("valid", reader.ReadDocumentValues(1)["id"][0].StringValue);
        Assert.Equal(101, reader.DecompressionCount);
    }

    [Fact(DisplayName = "Stored Fields: HasField validates values after finding the requested field")]
    public void HasField_RejectsUnknownValueKindAfterMatchingField()
    {
        string path = CreateIndex([CreateStringDocument("first")], blockSize: 1);
        long blockOffset = ReadBlockOffsets(path + ".fdx")[0];
        long rawDataOffset = ReadRawDataOffset(path + ".fdt", blockOffset);
        WriteByte(path + ".fdt", rawDataOffset + ValueKindOffset(), byte.MaxValue);

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");

        Assert.Throws<InvalidDataException>(() => reader.HasField(0, "id"));
    }

    [Fact(DisplayName = "Stored Fields: skipped values still reject negative lengths")]
    public void ReadDocumentValues_RejectsNegativeLengthWhenSkippingField()
    {
        string path = CreateIndex([CreateStringDocument("first"), CreateStringDocument("second")], blockSize: 1);
        long[] blockOffsets = ReadBlockOffsets(path + ".fdx");
        long rawDataOffset = ReadRawDataOffset(path + ".fdt", blockOffsets[0]);
        WriteInt32(path + ".fdt", rawDataOffset + ValueLengthOffset(), -1);

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");

        Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0, new HashSet<string>(StringComparer.Ordinal)));
        Assert.Equal("second", reader.ReadDocumentValues(1)["id"][0].StringValue);
    }

    [Fact(DisplayName = "Stored Fields: field and value counts are bounded by the document")]
    public void ReadDocumentValues_RejectsCountsBeyondDocumentBounds()
    {
        string fieldCountPath = CreateIndex([CreateStringDocument("first")], blockSize: 1);
        long fieldCountBlock = ReadBlockOffsets(fieldCountPath + ".fdx")[0];
        long fieldCountRaw = ReadRawDataOffset(fieldCountPath + ".fdt", fieldCountBlock);
        WriteInt32(fieldCountPath + ".fdt", fieldCountRaw, 1_000);
        using (var reader = StoredFieldsReader.Open(fieldCountPath + ".fdt", fieldCountPath + ".fdx"))
            Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0));

        string valueCountPath = CreateIndex([CreateStringDocument("first")], blockSize: 1);
        long valueCountBlock = ReadBlockOffsets(valueCountPath + ".fdx")[0];
        long valueCountRaw = ReadRawDataOffset(valueCountPath + ".fdt", valueCountBlock);
        WriteInt32(valueCountPath + ".fdt", valueCountRaw + ValueCountOffset(), 1_000);
        using var valueReader = StoredFieldsReader.Open(valueCountPath + ".fdt", valueCountPath + ".fdx");
        Assert.Throws<InvalidDataException>(() => valueReader.ReadDocumentValues(0));
    }

    [Fact(DisplayName = "Stored Fields: field and value counts cannot be negative")]
    public void ReadDocumentValues_RejectsNegativeCounts()
    {
        string fieldCountPath = CreateIndex([CreateStringDocument("first")], blockSize: 1);
        long fieldCountBlock = ReadBlockOffsets(fieldCountPath + ".fdx")[0];
        long fieldCountRaw = ReadRawDataOffset(fieldCountPath + ".fdt", fieldCountBlock);
        WriteInt32(fieldCountPath + ".fdt", fieldCountRaw, -1);
        using (var reader = StoredFieldsReader.Open(fieldCountPath + ".fdt", fieldCountPath + ".fdx"))
            Assert.Contains("-1", Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0)).Message, StringComparison.Ordinal);

        string valueCountPath = CreateIndex([CreateStringDocument("first")], blockSize: 1);
        long valueCountBlock = ReadBlockOffsets(valueCountPath + ".fdx")[0];
        long valueCountRaw = ReadRawDataOffset(valueCountPath + ".fdt", valueCountBlock);
        WriteInt32(valueCountPath + ".fdt", valueCountRaw + ValueCountOffset(), -1);
        using var valueReader = StoredFieldsReader.Open(valueCountPath + ".fdt", valueCountPath + ".fdx");
        Assert.Contains("-1", Assert.Throws<InvalidDataException>(() => valueReader.ReadDocumentValues(0)).Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Stored Fields: document field IDs must reference the segment name table")]
    public void ReadDocumentValues_RejectsFieldIdOutsideNameTable()
    {
        string path = CreateIndex([CreateStringDocument("first")], blockSize: 1);
        long blockOffset = ReadBlockOffsets(path + ".fdx")[0];
        long rawDataOffset = ReadRawDataOffset(path + ".fdt", blockOffset);
        WriteInt32(path + ".fdt", rawDataOffset + sizeof(int), int.MaxValue);

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");

        Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0));
    }

    [Fact(DisplayName = "Stored Fields: lengths cannot extend beyond the current document")]
    public void ReadDocumentValues_RejectsLengthBeyondDocument()
    {
        string path = CreateIndex([CreateStringDocument("first")], blockSize: 1);
        long blockOffset = ReadBlockOffsets(path + ".fdx")[0];
        long rawDataOffset = ReadRawDataOffset(path + ".fdt", blockOffset);
        WriteInt32(path + ".fdt", rawDataOffset + ValueLengthOffset(), int.MaxValue);

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");

        Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0));
    }

    [Theory(DisplayName = "Stored Fields: long values require exactly eight payload bytes")]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(16)]
    public void ReadDocumentValues_RejectsLongWithIncorrectLength(int length)
    {
        var document = new Dictionary<string, List<StoredFieldValue>>(StringComparer.Ordinal)
        {
            ["count"] = [StoredFieldValue.FromLong(42), StoredFieldValue.FromString("enough bytes for a longer value")]
        };
        string path = CreateIndex([document], blockSize: 1);
        long blockOffset = ReadBlockOffsets(path + ".fdx")[0];
        long rawDataOffset = ReadRawDataOffset(path + ".fdt", blockOffset);
        WriteInt32(path + ".fdt", rawDataOffset + ValueLengthOffset(), length);

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");

        Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0));
    }

    [Fact(DisplayName = "Stored Fields: document offsets must increase within the decompressed block")]
    public void ReadDocumentValues_RejectsNonMonotonicOffsets()
    {
        string path = CreateIndex([CreateStringDocument("first"), CreateStringDocument("second")], blockSize: 2);
        long blockOffset = ReadBlockOffsets(path + ".fdx")[0];
        WriteInt32(path + ".fdt", blockOffset + 3 * sizeof(int) + sizeof(int), 0);

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");

        Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(1));
    }

    [Fact(DisplayName = "Stored Fields: the first document offset is zero and within the block")]
    public void ReadDocumentValues_RejectsFirstOffsetOutsideBlock()
    {
        string path = CreateIndex([CreateStringDocument("first")], blockSize: 1);
        long blockOffset = ReadBlockOffsets(path + ".fdx")[0];
        int rawLength = ReadRawLength(path + ".fdt", blockOffset);
        WriteInt32(path + ".fdt", blockOffset + 3 * sizeof(int), rawLength);

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");

        Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(0));
    }

    private string CreateIndex(Dictionary<string, List<StoredFieldValue>>[] documents, int blockSize)
    {
        string path = Path.Combine(_fixture.Path, $"sf-corrupt-{Guid.NewGuid():N}");
        StoredFieldsWriter.Write(
            path + ".fdt",
            path + ".fdx",
            documents.Length,
            docId => documents[docId],
            blockSize,
            FieldCompressionPolicy.None);
        return path;
    }

    private static Dictionary<string, List<StoredFieldValue>> CreateStringDocument(string value)
        => new(StringComparer.Ordinal)
        {
            ["id"] = [StoredFieldValue.FromString(value)]
        };

    private static long[] ReadBlockOffsets(string fdxPath)
    {
        using var input = new IndexInput(fdxPath);
        using var frame = CodecFileReader.Open(input, StoredFieldsCodecFiles.Index);
        byte[] body = frame.ReadBody();
        int cursor = 2 * sizeof(int);
        if (frame.Metadata.FormatVersion >= 5)
        {
            int fieldNameCount = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(cursor));
            cursor += sizeof(int);
            for (int i = 0; i < fieldNameCount; i++)
            {
                int nameLength = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(cursor));
                cursor = checked(cursor + sizeof(int) + nameLength);
            }
        }

        int blockCount = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(cursor));
        cursor += sizeof(int);
        var offsets = new long[blockCount];
        for (int i = 0; i < blockCount; i++)
            offsets[i] = BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(cursor + i * sizeof(long)));
        return offsets;
    }

    private static long ReadRawDataOffset(string fdtPath, long blockOffset)
    {
        using var input = new FileStream(fdtPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        input.Position = blockOffset;
        Span<byte> header = stackalloc byte[3 * sizeof(int)];
        input.ReadExactly(header);
        int docCount = BinaryPrimitives.ReadInt32LittleEndian(header);
        return checked(blockOffset + header.Length + (long)docCount * sizeof(int));
    }

    private static int ValueKindOffset() => 3 * sizeof(int);

    private static int ValueLengthOffset() => checked(ValueKindOffset() + sizeof(byte));

    private static int ValueCountOffset() => 2 * sizeof(int);

    private static int ReadRawLength(string fdtPath, long blockOffset)
    {
        using var input = new FileStream(fdtPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        input.Position = blockOffset + sizeof(int);
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        input.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    private static void WriteByte(string path, long offset, byte value)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Position = offset;
        stream.WriteByte(value);
    }

    private static void WriteInt32(string path, long offset, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Position = offset;
        stream.Write(bytes);
    }
}
