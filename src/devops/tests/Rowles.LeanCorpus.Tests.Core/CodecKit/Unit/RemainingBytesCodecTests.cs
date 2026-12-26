using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;
using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Primitives;

namespace Rowles.LeanCorpus.Tests.Core.Codecs.CodecKit.Primitives;
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class RemainingBytesCodecTests
{
    // ═══════════════════════════════════════════════════
    //  Instance
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "RemainingBytesCodec: Instance is accessible and returns a RemainingBytesCodec")]
    public void Instance_IsAccessible()
    {
        var instance = RemainingBytesCodec.Instance;
        Assert.NotNull(instance);
        Assert.IsType<RemainingBytesCodec>(instance);
    }

    [Fact(DisplayName = "RemainingBytesCodec: Instance is a singleton")]
    public void Instance_IsSingleton()
    {
        Assert.Same(RemainingBytesCodec.Instance, RemainingBytesCodec.Instance);
    }

    // ═══════════════════════════════════════════════════
    //  Round-trip
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "RemainingBytesCodec: Round-trip arbitrary byte array")]
    public void RoundTrip_ArbitraryBytes()
    {
        byte[] value = [0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04];
        byte[] encoded = Codec.EncodeToArray(RemainingBytesCodec.Instance, value);
        byte[] decoded = Codec.Decode(RemainingBytesCodec.Instance, encoded);
        Assert.Equal(value, decoded);
    }

    [Fact(DisplayName = "RemainingBytesCodec: Round-trip empty array")]
    public void RoundTrip_EmptyArray()
    {
        byte[] value = [];
        byte[] encoded = Codec.EncodeToArray(RemainingBytesCodec.Instance, value);
        byte[] decoded = Codec.Decode(RemainingBytesCodec.Instance, encoded);
        Assert.Empty(decoded);
    }

    [Fact(DisplayName = "RemainingBytesCodec: Round-trip single byte")]
    public void RoundTrip_SingleByte()
    {
        byte[] value = [0xAB];
        byte[] encoded = Codec.EncodeToArray(RemainingBytesCodec.Instance, value);
        byte[] decoded = Codec.Decode(RemainingBytesCodec.Instance, encoded);
        Assert.Equal(value, decoded);
    }

    [Fact(DisplayName = "RemainingBytesCodec: Round-trip large array (10,240 bytes)")]
    public void RoundTrip_LargeArray()
    {
        var value = new byte[10_240];
        Random.Shared.NextBytes(value);
        byte[] encoded = Codec.EncodeToArray(RemainingBytesCodec.Instance, value);
        byte[] decoded = Codec.Decode(RemainingBytesCodec.Instance, encoded);
        Assert.Equal(value, decoded);
    }

    [Fact(DisplayName = "RemainingBytesCodec: Round-trip max-size small array (255 bytes)")]
    public void RoundTrip_255Bytes()
    {
        var value = new byte[255];
        for (int i = 0; i < value.Length; i++) value[i] = (byte)i;
        byte[] encoded = Codec.EncodeToArray(RemainingBytesCodec.Instance, value);
        byte[] decoded = Codec.Decode(RemainingBytesCodec.Instance, encoded);
        Assert.Equal(value, decoded);
    }

    // ═══════════════════════════════════════════════════
    //  Decode behaviour
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "RemainingBytesCodec: Decode on empty sequence returns empty array")]
    public void Decode_EmptySequence_ReturnsEmptyArray()
    {
        var seq = new ReadOnlySequence<byte>([]);
        var reader = new SequenceReader<byte>(seq);
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);

        byte[] result = RemainingBytesCodec.Instance.Decode(ref reader, ctx);
        Assert.Empty(result);
    }

    [Theory(DisplayName = "RemainingBytesCodec: Decode consumes all remaining bytes, in any number of segments")]
    [InlineData(0)]
    [InlineData(2)]
    public void Decode_ConsumesAllBytes(int alreadyRead)
    {
        byte[] data = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF];
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        int[][] ends = [[], [1], [2], [3], [5], [1, 2, 3, 4, 5], [2, 4]];
        foreach (int[] segmentEnds in ends)
        {
            var reader = new SequenceReader<byte>(ChaosReplayEnvelope.Split(data, segmentEnds));
            reader.Advance(alreadyRead);

            Assert.Equal(data[alreadyRead..], RemainingBytesCodec.Instance.Decode(ref reader, ctx));
            Assert.Equal(0, reader.Remaining);
        }
    }

    // ═══════════════════════════════════════════════════
    //  Encode behaviour
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "RemainingBytesCodec: Encode null writes empty span")]
    public void Encode_Null_WritesEmptySpan()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);

        RemainingBytesCodec.Instance.Encode(null!, buffer, ctx);

        Assert.Equal(0, buffer.WrittenCount);
    }

    // ═══════════════════════════════════════════════════
    //  Public API equivalence
    // ═══════════════════════════════════════════════════

    [Fact(DisplayName = "RemainingBytesCodec: Codec.Decode and Codec.EncodeToArray work with Instance")]
    public void StaticApi_WorksWithInstance()
    {
        byte[] value = [0x11, 0x22, 0x33];
        byte[] encoded = Codec.EncodeToArray(RemainingBytesCodec.Instance, value);
        byte[] decoded = Codec.Decode(RemainingBytesCodec.Instance, encoded);
        Assert.Equal(value, decoded);
    }

    [Fact(DisplayName = "RemainingBytesCodec: Encoded length equals source length")]
    public void EncodedLength_EqualsSourceLength()
    {
        byte[] value = [0x01, 0x02, 0x03, 0x04, 0x05];
        byte[] encoded = Codec.EncodeToArray(RemainingBytesCodec.Instance, value);
        Assert.Equal(value.Length, encoded.Length);
    }
}
