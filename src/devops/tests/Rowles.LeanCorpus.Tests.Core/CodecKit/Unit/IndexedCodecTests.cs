using System.Buffers;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Combinators;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Codecs.CodecKit.Combinators;
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class IndexedCodecTests : IDisposable
{
    private readonly string _dir;

    public IndexedCodecTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_idx_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    private IndexInput WriteAndOpen(string name, byte[] data)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, data);
        return new IndexInput(path);
    }

    // ═══════════════════════════════════════════════════
    //  Constructor
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "IndexedCodec: Uses the header codec and the cursor factory that it is given")]
    public void Constructor_SetsFields()
    {
        var codec = new IndexedCodec<int, string>(
            Codec.Int32LE,
            (header, input) => $"header={header},next={input.ReadByte()}");
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        var buffer = new ArrayBufferWriter<byte>();
        codec.EncodeHeader(42, buffer, ctx);
        Assert.Equal([42, 0, 0, 0], buffer.WrittenSpan.ToArray());

        string path = Path.Combine(_dir, "fields.bin");
        File.WriteAllBytes(path, [.. buffer.WrittenSpan, 7]);
        using var input = new IndexInput(path);
        Assert.Equal((42, "header=42,next=7"), codec.Decode(input, ctx));
    }

    // ═══════════════════════════════════════════════════
    //  EncodeHeader
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "IndexedCodec: EncodeHeader writes Int32LE header bytes correctly")]
    public void EncodeHeader_WritesCorrectBytes()
    {
        var codec = new IndexedCodec<int, string>(
            Codec.Int32LE,
            (header, _) => header.ToString());

        var buffer = new ArrayBufferWriter<byte>();
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        codec.EncodeHeader(255, buffer, ctx);

        byte[] expected = BitConverter.GetBytes(255);
        Assert.Equal(expected, buffer.WrittenSpan.ToArray());
    }

    [Fact(DisplayName = "IndexedCodec: EncodeHeader with VarUInt32 writes variable-length bytes")]
    public void EncodeHeader_VarUInt32()
    {
        var codec = new IndexedCodec<uint, string>(
            Codec.VarUInt32,
            (header, _) => header.ToString());

        var buffer = new ArrayBufferWriter<byte>();
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        codec.EncodeHeader(300, buffer, ctx);

        // VarUInt32 encoding of 300 is 2 bytes: 0xAC 0x02
        byte[] encoded = buffer.WrittenSpan.ToArray();
        Assert.Equal([0xAC, 0x02], encoded);
        Assert.Equal(300u, Codec.Decode(Codec.VarUInt32, encoded));
    }

    // ═══════════════════════════════════════════════════
    //  Decode
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "IndexedCodec: Decode returns correct header and cursor")]
    public void Decode_ReturnsCorrectHeaderAndCursor()
    {
        byte[] headerData = BitConverter.GetBytes(42);
        // File: 4 bytes header + 10 bytes body
        byte[] fileData = new byte[headerData.Length + 10];
        headerData.CopyTo(fileData, 0);

        using var input = WriteAndOpen("test_decode.bin", fileData);

        var codec = new IndexedCodec<int, IndexInput>(
            Codec.Int32LE,
            (header, bodyInput) => bodyInput);

        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        var (header, cursor) = codec.Decode(input, ctx);

        Assert.Equal(42, header);
        Assert.NotNull(cursor);
        Assert.Same(input, cursor);
    }

    [Fact(DisplayName = "IndexedCodec: Decode advances IndexInput position past the header")]
    public void Decode_AdvancesInputPastHeader()
    {
        byte[] headerData = BitConverter.GetBytes(100);
        byte[] bodyData = [0xAA, 0xBB, 0xCC, 0xDD];
        byte[] fileData = new byte[headerData.Length + bodyData.Length];
        headerData.CopyTo(fileData, 0);
        bodyData.CopyTo(fileData, headerData.Length);

        using var input = WriteAndOpen("test_advance.bin", fileData);

        var codec = new IndexedCodec<int, IndexInput>(
            Codec.Int32LE,
            (_, bodyInput) => bodyInput);

        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        var (_, cursor) = codec.Decode(input, ctx);

        // Input position should be at start of body (after 4-byte header)
        Assert.Equal(4, input.Position);

        // Reading from cursor (same as input) should give body bytes
        byte[] body = cursor.ReadBytes(4);
        Assert.Equal(bodyData, body);
    }

    [Fact(DisplayName = "IndexedCodec: Cursor factory receives the decoded header and the underlying IndexInput")]
    public void CursorFactory_ReceivesHeaderAndInput()
    {
        byte[] headerData = BitConverter.GetBytes(77);
        byte[] fileData = new byte[headerData.Length + 5];
        headerData.CopyTo(fileData, 0);

        using var input = WriteAndOpen("test_factory.bin", fileData);

        int capturedHeader = 0;
        IndexInput? capturedInput = null;

        var codec = new IndexedCodec<int, string>(
            Codec.Int32LE,
            (header, bodyInput) =>
            {
                capturedHeader = header;
                capturedInput = bodyInput;
                return $"cursor:{header}";
            });

        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        var (header, cursor) = codec.Decode(input, ctx);

        Assert.Equal(77, header);
        Assert.Equal(77, capturedHeader);
        Assert.Same(input, capturedInput);
        Assert.Equal("cursor:77", cursor);
    }

    // ═══════════════════════════════════════════════════
    //  Round-trip
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "IndexedCodec: Encode + Decode round-trip preserves header value")]
    public void EncodeDecode_RoundTripPreservesHeader()
    {
        var codec = new IndexedCodec<int, IndexInput>(
            Codec.Int32LE,
            (_, bodyInput) => bodyInput);

        // Encode header
        var buffer = new ArrayBufferWriter<byte>();
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        codec.EncodeHeader(2024, buffer, ctx);

        // Write to a file with header + some body bytes
        byte[] headerBytes = buffer.WrittenSpan.ToArray();
        byte[] bodyBytes = [0xFF, 0xFE, 0xFD, 0xFC];
        byte[] fileData = new byte[headerBytes.Length + bodyBytes.Length];
        headerBytes.CopyTo(fileData, 0);
        bodyBytes.CopyTo(fileData, headerBytes.Length);

        using var input = WriteAndOpen("test_rt.bin", fileData);

        var (decodedHeader, decodedCursor) = codec.Decode(input, ctx);
        Assert.Equal(2024, decodedHeader);

        byte[] body = decodedCursor.ReadBytes(4);
        Assert.Equal(bodyBytes, body);
    }

    // ═══════════════════════════════════════════════════
    //  Complex header types
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "IndexedCodec: Works with float header")]
    public void FloatHeader_Works()
    {
        var codec = new IndexedCodec<float, string>(
            Codec.Float32LE,
            (header, _) => $"float:{header:F2}");

        var buffer = new ArrayBufferWriter<byte>();
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        codec.EncodeHeader(3.14f, buffer, ctx);

        byte[] headerBytes = buffer.WrittenSpan.ToArray();
        byte[] fileData = new byte[headerBytes.Length + 1];
        headerBytes.CopyTo(fileData, 0);

        using var input = WriteAndOpen("test_float.bin", fileData);
        var (header, cursor) = codec.Decode(input, ctx);

        Assert.Equal(3.14f, header, 4);
        Assert.Equal("float:3.14", cursor);
    }

    [Theory(DisplayName = "IndexedCodec: An error in the header names the codec's label")]
    [InlineData("MyIndex", "<MyIndex>")]
    [InlineData(null, "<Indexed>")]
    public void HeaderError_NamesTheLabel(string? label, string expected)
    {
        var header = Codec.Int32LE.Validate(static value => value > 0, "positive");
        Func<int, IndexInput, string> cursor = static (value, _) => value.ToString();
        var codec = label is null ? new IndexedCodec<int, string>(header, cursor) : new IndexedCodec<int, string>(header, cursor, label);
        var context = new CodecContext(CodecOptions.Default, CodecRegistry.Default);

        var writing = Assert.Throws<CodecValidationException>(() => codec.EncodeHeader(-1, new ArrayBufferWriter<byte>(), context));
        Assert.StartsWith(expected, writing.Path);

        using var input = WriteAndOpen("negative.bin", [0xFF, 0xFF, 0xFF, 0xFF]);
        var reading = Assert.Throws<CodecValidationException>(() => codec.Decode(input, context));
        Assert.StartsWith(expected, reading.Path);
        Assert.Equal(string.Empty, context.CurrentPath);
    }

    // ═══════════════════════════════════════════════════
    //  String header
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "IndexedCodec: Works with Utf8String header codec")]
    public void StringHeader_Works()
    {
        var codec = new IndexedCodec<string, string>(
            Codec.LengthPrefixed(Codec.VarInt32, Codec.Utf8StringRemaining(), TrailingDataPolicy.Allow),
            (header, _) => $"cursor_for_{header}");

        var buffer = new ArrayBufferWriter<byte>();
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        codec.EncodeHeader("hello", buffer, ctx);

        byte[] headerBytes = buffer.WrittenSpan.ToArray();
        using var input = WriteAndOpen("test_str.bin", headerBytes);

        var (header, cursor) = codec.Decode(input, ctx);
        Assert.Equal("hello", header);
        Assert.Equal("cursor_for_hello", cursor);
    }
}
