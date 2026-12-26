using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Compression.LZ4;
using Rowles.LeanCorpus.Compression.Snappy;
using Rowles.LeanCorpus.Compression.Zstandard;
using Xunit;

namespace Rowles.LeanCorpus.Tests.AOTSmoke;

public class CompressionSmokeTests
{
    [Fact]
    public void Lz4Codec_RegisteredAfterExplicitRegister()
    {
        Lz4Compression.Register();
        Assert.True(
            CompressionCodecRegistry.TryGet((byte)FieldCompressionPolicy.Lz4, out var codec));
        AssertRestores(codec);
    }

    [Fact]
    public void SnappyCodec_RegisteredAfterExplicitRegister()
    {
        SnappyCompression.Register();
        Assert.True(
            CompressionCodecRegistry.TryGet((byte)FieldCompressionPolicy.Snappy, out var codec));
        AssertRestores(codec);
    }

    [Fact]
    public void ZstandardCodec_RegisteredAfterExplicitRegister()
    {
        ZstandardCompression.Register();
        Assert.True(
            CompressionCodecRegistry.TryGet((byte)FieldCompressionPolicy.Zstandard, out var codec));
        AssertRestores(codec);
    }

    private static void AssertRestores(IFieldCompressionCodec? codec)
    {
        Assert.NotNull(codec);
        byte[] original = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("the quick brown fox ", 100)));
        byte[] compressed = codec.Compress(original);
        Assert.InRange(compressed.Length, 1, original.Length / 2);
        Assert.Equal(original, codec.Decompress(compressed, original.Length));
    }
}
