using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class StoredFieldsAndTermVectorsCanonicalFrameTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public StoredFieldsAndTermVectorsCanonicalFrameTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "Stored Fields: direct and stream writers emit checksummed canonical pairs with monotonic offsets")]
    public void StoredFields_WritersEmitCanonicalPairsWithMonotonicOffsets()
    {
        Assert.Equal(5, CodecConstants.StoredFieldsVersion);
        Assert.Equal(5, StoredFieldsCodecFiles.Data.CurrentFormatVersion);
        Assert.Equal(5, StoredFieldsCodecFiles.Index.CurrentFormatVersion);
        Assert.Equal(5, CodecCatalog.Default.GetFile(StoredFieldsCodecFiles.Data.FormatId).CurrentFormatVersion);
        Assert.Equal(5, CodecCatalog.Default.GetFile(StoredFieldsCodecFiles.Index.FormatId).CurrentFormatVersion);
        foreach (bool streaming in new[] { false, true })
        {
            string path = Path.Combine(_fixture.Path, $"stored-canonical-{streaming}-{Guid.NewGuid():N}");
            if (streaming)
            {
                using var writer = new StoredFieldsStreamWriter(path + ".fdt", path + ".fdx", blockSize: 2);
                for (int docId = 0; docId < 5; docId++)
                    writer.AddDocument(CreateStoredDocument(docId));
            }
            else
            {
                StoredFieldsWriter.Write(
                    path + ".fdt",
                    path + ".fdx",
                    5,
                    docId => CreateStoredDocument(docId).ToDictionary(
                        static pair => pair.Key,
                        static pair => pair.Value.ToList()),
                    blockSize: 2);
            }

            Assert.All([".fdt", ".fdx"], extension => Assert.Equal("LCCF"u8.ToArray(), File.ReadAllBytes(path + extension)[..4]));
            using var dataInput = new IndexInput(path + ".fdt");
            using var dataFrame = CodecFileReader.Open(dataInput, StoredFieldsCodecFiles.Data);
            Assert.Equal(5, dataFrame.Metadata.FormatVersion);
            dataFrame.ValidateChecksum();

            using var indexInput = new IndexInput(path + ".fdx");
            using var indexFrame = CodecFileReader.Open(indexInput, StoredFieldsCodecFiles.Index);
            Assert.Equal(5, indexFrame.Metadata.FormatVersion);
            indexFrame.ValidateChecksum();
            indexInput.Seek(indexFrame.Metadata.BodyStart);
            Assert.Equal(2, indexInput.ReadInt32());
            Assert.Equal(5, indexInput.ReadInt32());
            Assert.Equal(["id", "number"],
                StoredFieldsBlockEncoder.ReadFieldNameTable(indexInput, indexFrame.BodyEnd));
            Assert.Equal(3, indexInput.ReadInt32());
            long[] offsets = [indexInput.ReadInt64(), indexInput.ReadInt64(), indexInput.ReadInt64()];
            Assert.Equal(dataFrame.Metadata.BodyStart + sizeof(int) + sizeof(byte), offsets[0]);
            Assert.True(offsets[0] < offsets[1] && offsets[1] < offsets[2]);

            using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");
            Assert.Equal("doc-4", reader.ReadDocument(4)["id"].Single());
        }
    }

    [Theory]
    [InlineData(".fdt")]
    [InlineData(".fdx")]
    public void StoredFields_RejectsFutureCanonicalVersion(string extension)
    {
        string path = Path.Combine(_fixture.Path, $"stored-future-{Guid.NewGuid():N}");
        StoredFieldsWriter.Write(path + ".fdt", path + ".fdx", 1, _ => CreateStoredDocument(0)
            .ToDictionary(static pair => pair.Key, static pair => pair.Value.ToList()));
        using (var stream = new FileStream(path + extension, FileMode.Open, FileAccess.Write))
        {
            stream.Position = sizeof(uint) + 2 * sizeof(byte);
            Span<byte> version = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(version, 6);
            stream.Write(version);
        }
        var error = Assert.Throws<CodecFileException>(() => StoredFieldsReader.Open(path + ".fdt", path + ".fdx"));
        Assert.Equal(CodecFileErrorCode.UnsupportedFormatVersion, error.ErrorCode);
    }

    [Fact(DisplayName = "Stored Fields: reader accepts the v2 custom-header pair")]
    public void StoredFields_ReaderAcceptsV2CustomPair()
    {
        string path = Path.Combine(_fixture.Path, $"stored-v2-{Guid.NewGuid():N}");
        var raw = new ArrayBufferWriter<byte>();
        raw.WriteInt32(1);
        byte[] name = Encoding.UTF8.GetBytes("id");
        raw.WriteInt32(name.Length);
        raw.WriteBytes(name);
        raw.WriteInt32(1);
        raw.WriteByte((byte)StoredFieldValueKind.String);
        byte[] value = Encoding.UTF8.GetBytes("legacy-v2");
        raw.WriteInt32(value.Length);
        raw.WriteBytes(value);
        var (compressed, compressedLength) = StoredFieldCompression.Compress(
            raw.WrittenSpan, FieldCompressionPolicy.Deflate);

        var dataBody = new ArrayBufferWriter<byte>();
        dataBody.WriteInt32(16);
        dataBody.WriteByte((byte)FieldCompressionPolicy.Deflate);
        dataBody.WriteInt32(1);
        dataBody.WriteInt32(raw.WrittenCount);
        dataBody.WriteInt32(compressedLength);
        dataBody.WriteInt32(0);
        dataBody.WriteBytes(compressed.AsSpan(0, compressedLength));

        var indexBody = new ArrayBufferWriter<byte>();
        indexBody.WriteInt32(16);
        indexBody.WriteInt32(1);
        indexBody.WriteInt32(1);
        indexBody.WriteInt64(sizeof(byte) + sizeof(int) + sizeof(byte));
        WriteCustomFrame(path + ".fdt", StoredFieldsFileHeader.V2, dataBody.WrittenSpan.ToArray());
        WriteCustomFrame(path + ".fdx", StoredFieldsFileHeader.V2, indexBody.WrittenSpan.ToArray());

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");
        Assert.Equal("legacy-v2", reader.ReadDocument(0)["id"].Single());
    }

    [Fact(DisplayName = "Stored Fields: paired canonical versions must match")]
    public void StoredFields_RejectsMismatchedPairVersions()
    {
        string path = Path.Combine(_fixture.Path, $"stored-mismatch-{Guid.NewGuid():N}");
        StoredFieldsWriter.Write(path + ".fdt", path + ".fdx", 1, _ =>
            new Dictionary<string, List<StoredFieldValue>>(StringComparer.Ordinal));

        int blockSize;
        int docCount;
        long[] blockOffsets;
        using (var indexInput = new IndexInput(path + ".fdx"))
        using (var indexFrame = CodecFileReader.Open(indexInput, StoredFieldsCodecFiles.Index))
        {
            blockSize = indexInput.ReadInt32();
            docCount = indexInput.ReadInt32();
            _ = StoredFieldsBlockEncoder.ReadFieldNameTable(indexInput, indexFrame.BodyEnd);
            int blockCount = indexInput.ReadInt32();
            blockOffsets = new long[blockCount];
            for (int i = 0; i < blockCount; i++)
                blockOffsets[i] = indexInput.ReadInt64();
        }

        CodecFileWriter.WriteAtomically(
            path + ".fdx",
            StoredFieldsCodecFiles.Index.FormatId,
            StoredFieldsFileHeader.V4,
            durable: false,
            output =>
            {
                output.WriteInt32(blockSize);
                output.WriteInt32(docCount);
                output.WriteInt32(blockOffsets.Length);
                foreach (long blockOffset in blockOffsets)
                    output.WriteInt64(blockOffset);
            });

        var error = Assert.Throws<InvalidDataException>(() => StoredFieldsReader.Open(path + ".fdt", path + ".fdx"));
        Assert.Contains("Mismatched stored fields versions", error.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Term Vectors: direct and stream writers emit checksummed canonical pairs with monotonic offsets")]
    public void TermVectors_WritersEmitCanonicalPairsWithMonotonicOffsets()
    {
        foreach (bool streaming in new[] { false, true })
        {
            string path = Path.Combine(_fixture.Path, $"vectors-canonical-{streaming}-{Guid.NewGuid():N}");
            var docs = Enumerable.Range(0, 3).Select(CreateTermVectorDocument).ToArray();
            if (streaming)
            {
                using var writer = new TermVectorsStreamWriter(path + ".tvd", path + ".tvx");
                foreach (var document in docs)
                    writer.AddDocument(document);
            }
            else
            {
                TermVectorsWriter.Write(path + ".tvd", path + ".tvx", docs);
            }

            Assert.All([".tvd", ".tvx"], extension => Assert.Equal("LCCF"u8.ToArray(), File.ReadAllBytes(path + extension)[..4]));
            using var dataInput = new IndexInput(path + ".tvd");
            using var dataFrame = CodecFileReader.Open(dataInput, TermVectorsCodecFiles.Data);
            dataFrame.ValidateChecksum();

            using var indexInput = new IndexInput(path + ".tvx");
            using var indexFrame = CodecFileReader.Open(indexInput, TermVectorsCodecFiles.Index);
            indexFrame.ValidateChecksum();
            indexInput.Seek(indexFrame.Metadata.BodyStart);
            Assert.Equal(3, indexInput.ReadInt32());
            long[] offsets = [indexInput.ReadInt64(), indexInput.ReadInt64(), indexInput.ReadInt64()];
            Assert.Equal(dataFrame.Metadata.BodyStart, offsets[0]);
            Assert.True(offsets[0] < offsets[1] && offsets[1] < offsets[2]);

            using var reader = TermVectorsReader.Open(path + ".tvd", path + ".tvx");
            Assert.Equal("term-2", reader.GetTermVector(2)["body"].Single().Term);
        }
    }

    [Fact(DisplayName = "Term Vectors: reader accepts the declared v3 trailer pair")]
    public void TermVectors_ReaderAcceptsV3TrailerPair()
    {
        string path = Path.Combine(_fixture.Path, $"vectors-v3-trailer-{Guid.NewGuid():N}");
        TermVectorsWriter.Write(path + ".tvd", path + ".tvx", [CreateTermVectorDocument(0)]);

        var (dataBody, dataBodyStart) = ReadCanonicalBody(path + ".tvd", TermVectorsCodecFiles.Data);
        var (indexBody, _) = ReadCanonicalBody(path + ".tvx", TermVectorsCodecFiles.Index);
        AdjustOffsets(indexBody, offsetTableStart: sizeof(int), count: 1, sizeof(byte) - dataBodyStart);
        WriteTrailerFrame(path + ".tvd", 3, dataBody);
        WriteTrailerFrame(path + ".tvx", 3, indexBody);

        using var reader = TermVectorsReader.Open(path + ".tvd", path + ".tvx");
        Assert.Equal("term-0", reader.GetTermVector(0)["body"].Single().Term);
    }

    [Fact(DisplayName = "Term Vectors: paired canonical versions must match")]
    public void TermVectors_RejectsMismatchedPairVersions()
    {
        string path = Path.Combine(_fixture.Path, $"vectors-mismatch-{Guid.NewGuid():N}");
        TermVectorsWriter.Write(path + ".tvd", path + ".tvx", [CreateTermVectorDocument(0)]);
        PatchCanonicalFormatVersion(path + ".tvx", 2);

        var error = Assert.Throws<InvalidDataException>(() => TermVectorsReader.Open(path + ".tvd", path + ".tvx"));
        Assert.Contains("Mismatched term vectors versions", error.Message, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Term Vectors: A Document That Does Not End Where The Next One Starts Is Refused")]
    [InlineData(-4)]
    [InlineData(-1)]
    [InlineData(1)]
    public void TermVectors_DocumentPastItsOwnBytes_IsRefused(int shift)
    {
        string basePath = Path.Combine(_fixture.Path, Guid.NewGuid().ToString("N"));
        TermVectorsWriter.Write(basePath + ".tvd", basePath + ".tvx",
            [new() { ["title"] = [] }, new() { ["title"] = [] }, CreateTermVectorDocument(2)]);

        // Move the start of the second document. The first one ends with a term count of four zero
        // bytes, which read as a document without fields.
        var (body, _) = ReadCanonicalBody(basePath + ".tvx", TermVectorsCodecFiles.Index);
        var second = body.AsSpan(sizeof(int) + sizeof(long), sizeof(long));
        BinaryPrimitives.WriteInt64LittleEndian(second, BinaryPrimitives.ReadInt64LittleEndian(second) + shift);
        CodecFileWriter.WriteAtomically(
            basePath + ".tvx", TermVectorsCodecFiles.Index.FormatId, CodecConstants.TermVectorsVersion,
            durable: false, output => output.WriteBytes(body));

        using var reader = TermVectorsReader.Open(basePath + ".tvd", basePath + ".tvx");
        Assert.Throws<InvalidDataException>(() => reader.GetTermVector(0));
        Assert.Equal(CreateTermVectorDocument(2).Count, reader.GetTermVector(2).Count);
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<StoredFieldValue>> CreateStoredDocument(int docId)
        => new Dictionary<string, IReadOnlyList<StoredFieldValue>>(StringComparer.Ordinal)
        {
            ["id"] = [StoredFieldValue.FromString($"doc-{docId}")],
            ["number"] = [StoredFieldValue.FromLong(docId)]
        };

    private static Dictionary<string, List<TermVectorEntry>> CreateTermVectorDocument(int docId)
        => new(StringComparer.Ordinal)
        {
            ["body"] =
            [
                new TermVectorEntry($"term-{docId}", 1, [docId], null, [docId * 2], [docId * 2 + 1])
            ]
        };

    private static (byte[] Body, long BodyStart) ReadCanonicalBody(string path, CodecFileDescriptor descriptor)
    {
        using var input = new IndexInput(path);
        using var frame = CodecFileReader.Open(input, descriptor);
        return (frame.ReadBody(), frame.Metadata.BodyStart);
    }

    private static void AdjustOffsets(byte[] body, int offsetTableStart, int count, long delta)
    {
        for (int i = 0; i < count; i++)
        {
            Span<byte> bytes = body.AsSpan(offsetTableStart + i * sizeof(long), sizeof(long));
            BinaryPrimitives.WriteInt64LittleEndian(bytes, BinaryPrimitives.ReadInt64LittleEndian(bytes) + delta);
        }
    }

    private static void WriteCustomFrame(string path, byte version, byte[] body)
    {
        using var output = new IndexOutput(path);
        output.WriteByte(version);
        output.WriteBytes(body);
    }

    private static void WriteTrailerFrame(string path, byte version, byte[] body)
    {
        using var output = new IndexOutput(path);
        output.WriteByte(version);
        output.WriteBytes(body);
        output.WriteInt64(body.Length);
    }

    private static void PatchCanonicalFormatVersion(string path, int version)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.Position = sizeof(uint) + sizeof(byte) + sizeof(byte);
        stream.Write(BitConverter.GetBytes(version));
    }
}
