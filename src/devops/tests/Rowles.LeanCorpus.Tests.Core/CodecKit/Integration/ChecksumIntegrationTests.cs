using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Checksum;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;
[Category(TestCategory.Integration)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class ChecksumIntegrationTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public ChecksumIntegrationTests(TestDirectoryFixture fixture) => _fixture = fixture;

    private string TempFile(string name) => Path.Combine(_fixture.Path, name);

    [Fact(DisplayName = "VersionEnvelope → WithChecksum(Header): write→read integrity passes")]
    public void VersionEnvelope_WithChecksumHeader_RoundTrip() => AssertEnvelope(ChecksumAlgorithms.Crc32, ChecksumPlacement.Header, 1024);

    [Fact(DisplayName = "Corrupt one byte in body → ChecksumMismatchException with Header placement")]
    public void CorruptBody_Header_ThrowsChecksumMismatch()
    {
        var path = TempFile("checksum_header_corrupt.dat");
        byte[] body = new byte[1024];
        Random.Shared.NextBytes(body);

        var inner = Codec.WithChecksum(Codec.BytesOwned(1024), ChecksumAlgorithms.Crc32, ChecksumPlacement.Header);
        byte[] checkedBody = Codec.EncodeToArray(inner, body);

        // Write to file
        using (var output = new IndexOutput(path))
        {
            output.WriteByte(1);
            output.WriteVarInt(checkedBody.Length);
            output.WriteBytes(checkedBody);
            output.Flush();
        }

        // Read back, corrupt body (not the checksum header)
        byte[] fileBytes = File.ReadAllBytes(path);
        // Find body offset: version(1) + VarInt(varies)
        long headerEnd = 0;
        using (var probe = new IndexInput(path))
        {
            probe.ReadByte(); // version
            probe.ReadVarInt(); // bodyLen
            headerEnd = probe.Position;
        }

        // Corrupt a byte in the body (after checksum)
        long corruptOffset = headerEnd + 4 + 10; // after 4-byte CRC header + 10 bytes into body
        if (corruptOffset < fileBytes.Length)
        {
            fileBytes[corruptOffset] ^= 0xFF;
            File.WriteAllBytes(path, fileBytes);
        }

        // Read and decode → should fail
        using var input = new IndexInput(path);
        input.ReadByte();
        int bodyLen = input.ReadVarInt();
        byte[] rawBody = new byte[bodyLen];
        for (long i = 0; i < bodyLen; i++)
            rawBody[i] = input.ReadByte();

        Assert.Throws<ChecksumMismatchException>(() => Codec.Decode(inner, rawBody));
    }

    [Fact(DisplayName = "VersionEnvelope → WithChecksum(Trailer): write→read integrity passes")]
    public void VersionEnvelope_WithChecksumTrailer_RoundTrip() => AssertEnvelope(ChecksumAlgorithms.XxHash64, ChecksumPlacement.Trailer, 512);

    [Theory(DisplayName = "Corrupt one byte in trailer body → ChecksumMismatchException")]
    [InlineData(0)]
    [InlineData(255)]
    [InlineData(511)]
    public void CorruptBody_Trailer_ThrowsChecksumMismatch(int position)
    {
        var body = new byte[512];
        Random.Shared.NextBytes(body);
        var codec = Codec.WithChecksum(Codec.BytesOwned(512), ChecksumAlgorithms.Crc32, ChecksumPlacement.Trailer);
        byte[] encoded = Codec.EncodeToArray(codec, body);
        Assert.Equal(516, encoded.Length);
        Assert.Equal(body, Codec.Decode(codec, encoded));

        encoded[position] ^= 0x01;

        Assert.Throws<ChecksumMismatchException>(() => Codec.Decode(codec, encoded));
    }

    [Fact(DisplayName = "Checksum algorithm is identifiable in error")]
    public void ChecksumMismatch_AlgorithmId_InError()
    {
        byte[] body = new byte[64];
        Random.Shared.NextBytes(body);

        var inner = Codec.WithChecksum(Codec.BytesOwned(64), ChecksumAlgorithms.Crc32, ChecksumPlacement.Header);
        byte[] checkedBody = Codec.EncodeToArray(inner, body);

        // Corrupt body
        checkedBody[4 + 5] ^= 0xFF;

        var ex = Assert.Throws<ChecksumMismatchException>(() => Codec.Decode(inner, checkedBody));
        Assert.Equal("crc32", ex.AlgorithmId);
    }

    private void AssertEnvelope(ChecksumAlgorithmId algorithm, ChecksumPlacement placement, int length)
    {
        byte[] body = [.. Enumerable.Range(0, length).Select(static i => (byte)(i * 7))];
        var inner = Codec.WithChecksum(Codec.BytesOwned(length), algorithm, placement);
        var codec = Codec.VersionEnvelope<byte[], byte>(
            Codec.UInt8,
            Codec.VarInt64,
            unknown: static (version, _) => throw new InvalidDataException($"Version {version} is unknown."),
            Codec.VersionCase<byte[], byte[]>((byte)3, "checked", inner));
        var path = TempFile($"checksum_{placement}.dat");
        using (var output = new IndexOutput(path))
            CodecFileHeader.Write(output, codec, body);

        byte[] written = File.ReadAllBytes(path);
        byte[] checkedBody = Codec.EncodeToArray(inner, body);
        Assert.Equal([3, .. Codec.EncodeToArray(Codec.VarInt64, (long)checkedBody.Length), .. checkedBody], written);
        Assert.Equal(body, Codec.Decode(codec, written));

        written[^(length / 2)] ^= 1;
        Assert.Throws<ChecksumMismatchException>(() => Codec.Decode(codec, written));
    }
}
