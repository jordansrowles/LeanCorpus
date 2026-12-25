using FsCheck;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;
[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
[Technique(TestTechnique.PropertyBased)]
public sealed class CompressionFuzzTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public CompressionFuzzTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Property(MaxTest = 50)]
    public void AnyByteArray_CompressDecompress_Identical(byte[] data)
    {
        var codec = Codec.WithCompression(
            Codec.BytesOwned(data.Length));

        byte[] compressed = Codec.EncodeToArray(codec, data);
        byte[] decompressed = Codec.Decode(codec, compressed);

        Assert.Equal(data, decompressed);
    }

    [Fact(DisplayName = "Empty byte[] → compress → decompress → empty")]
    public void EmptyArray_CompressDecompress_Empty()
    {
        var codec = Codec.WithCompression(
            Codec.BytesOwned(0));

        byte[] compressed = Codec.EncodeToArray(codec, Array.Empty<byte>());
        byte[] decompressed = Codec.Decode(codec, compressed);

        Assert.Empty(decompressed);
    }

    [Theory(DisplayName = "Compression shrinks repetitive data and restores data it cannot shrink")]
    [InlineData(true)]
    [InlineData(false)]
    public void RandomAndRepetitiveData_AreRestored(bool random)
    {
        var data = new byte[4096];
        if (random)
            new Random(17).NextBytes(data); // NOSONAR: S2245, a seeded generator makes the data reproducible; nothing here is security-sensitive.
        var codec = Codec.WithCompression(Codec.BytesOwned(data.Length));

        byte[] compressed = Codec.EncodeToArray(codec, data);

        if (random)
            Assert.True(compressed.Length >= data.Length, $"{compressed.Length} bytes");
        else
            Assert.True(compressed.Length < data.Length / 10, $"{compressed.Length} bytes");
        Assert.Equal(data, Codec.Decode(codec, compressed));
    }
}
