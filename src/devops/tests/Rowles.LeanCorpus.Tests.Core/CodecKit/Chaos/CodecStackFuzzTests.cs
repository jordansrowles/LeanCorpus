using FsCheck;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Checksum;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Enums;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;
[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
[Technique(TestTechnique.PropertyBased)]
public sealed class CodecStackFuzzTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public CodecStackFuzzTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Property(MaxTest = 30)]
    public void LayeredCodecs_LengthPrefixed_Checksum_FixedFrame_RoundTrip(byte[] payload)
    {
        if (payload.Length == 0 || payload.Length > 256) return; // keep sizes manageable, skip empty
        // Layer: LengthPrefixed → WithChecksum(Trailer) → FixedFrame
        var inner = Codec.FixedFrame(payload.Length, Codec.BytesOwnedRemaining(),
            FramePadding.Exact, TrailingDataPolicy.Allow);
        var withChecksum = Codec.WithChecksum(inner, ChecksumAlgorithms.Crc32, ChecksumPlacement.Trailer);
        var outer = Codec.LengthPrefixed(Codec.VarUInt32, withChecksum, TrailingDataPolicy.Allow);

        byte[] encoded = Codec.EncodeToArray(outer, payload);
        byte[] decoded = Codec.Decode(outer, encoded);

        Assert.Equal(payload, decoded);
        Assert.Equal(payload, encoded[^(payload.Length + 4)..^4]);

        byte[] damaged = [.. encoded];
        damaged[encoded.Length - 1 - payload[0] % (payload.Length + 4)] ^= 0x10;
        Assert.Throws<ChecksumMismatchException>(() => Codec.Decode(outer, damaged));
    }

    [Property(MaxTest = 30)]
    public void LayeredCodecs_Compression_Checksum_RoundTrip(byte[] payload)
    {
        if (payload.Length > 1024) return;

        // Layer: WithCompression → WithChecksum(Header)
        var inner = Codec.WithCompression(Codec.BytesOwned(payload.Length));
        var outer = Codec.WithChecksum(inner, ChecksumAlgorithms.Crc32, ChecksumPlacement.Header);

        byte[] encoded = Codec.EncodeToArray(outer, payload);
        byte[] decoded = Codec.Decode(outer, encoded);

        Assert.Equal(payload, decoded);
        Assert.Equal(Codec.EncodeToArray(inner, payload), encoded[4..]);

        byte[] damaged = [.. encoded];
        damaged[payload.Length % 4] ^= 0x10; // in the checksum, as the decompressor may refuse a damaged body first
        Assert.Throws<ChecksumMismatchException>(() => Codec.Decode(outer, damaged));
    }

    [Fact(DisplayName = "Codecs may be nested to MaxNestingDepth")]
    public void DeepNesting_NearMaxDepth_Succeeds()
    {
        byte[] payload = [0x42];
        int limit = CodecOptions.Default.MaxNestingDepth;
        Assert.Equal(64, limit);
        var codec = Nested(limit);

        Assert.Equal(payload, Codec.Decode(codec, Codec.EncodeToArray(codec, payload)));
    }

    [Theory(DisplayName = "Exceeding MaxNestingDepth throws DepthExceeded")]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(64)]
    public void ExceedMaxNestingDepth_Throws(int limit)
    {
        var options = new CodecOptions { MaxNestingDepth = limit };
        var allowed = Nested(limit);
        var tooDeep = Nested(limit + 1);

        Assert.Equal([1], Codec.Decode(allowed, Codec.EncodeToArray(allowed, [1]), options: options));
        var error = Assert.Throws<LimitExceededException>(() => Codec.Decode(tooDeep, Codec.EncodeToArray(tooDeep, [1]), options: options));
        Assert.Equal(CodecErrorCode.DepthExceeded, error.ErrorCode);
    }

    [Property(MaxTest = 30)]
    public void FixedFrame_RandomSize_AndPayload_FitsOrThrowsAppropriately(int frameSize, byte[] payload)
    {
        // Constrain sizes to avoid extremes
        if (frameSize <= 0 || frameSize > 256) return;
        if (payload.Length > 256) return;

        var codec = Codec.FixedFrame(frameSize, Codec.BytesOwned(payload.Length),
            FramePadding.ZeroFill, TrailingDataPolicy.Allow);

        if (payload.Length <= frameSize)
        {
            byte[] encoded = Codec.EncodeToArray(codec, payload);
            Assert.Equal([.. payload, .. new byte[frameSize - payload.Length]], encoded);
            byte[] decoded = Codec.Decode(codec, encoded);
            Assert.Equal(payload, decoded);
        }
        else
        {
            Assert.Throws<FrameOverflowException>(() =>
                Codec.EncodeToArray(codec, payload));
        }
    }

    private static ICodec<byte[]> Nested(int depth)
    {
        var codec = Codec.BytesOwnedRemaining();
        for (int i = 0; i < depth; i++)
            codec = Codec.LengthPrefixed(Codec.VarUInt32, codec, TrailingDataPolicy.Allow);
        return codec;
    }
}
