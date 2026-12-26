using FsCheck;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Enums;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;
[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
[Technique(TestTechnique.PropertyBased)]
public sealed class PrimitiveFuzzTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public PrimitiveFuzzTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Property]
    public void VarInt32_RoundTrip_AllIntegers(int value)
    {
        byte[] encoded = Codec.EncodeToArray(Codec.VarInt32, value);
        Assert.Equal(SevenBitGroups((uint)(value << 1) ^ (uint)(value >> 31)), encoded);
        Assert.Equal(value, Codec.Decode(Codec.VarInt32, encoded));
    }

    [Property]
    public void VarInt64_RoundTrip_AllLongs(long value)
    {
        byte[] encoded = Codec.EncodeToArray(Codec.VarInt64, value);
        Assert.Equal(SevenBitGroups((ulong)(value << 1) ^ (ulong)(value >> 63)), encoded);
        Assert.Equal(value, Codec.Decode(Codec.VarInt64, encoded));
    }

    [Property]
    public void VarUInt32_RoundTrip_AllUInts(uint value)
    {
        byte[] encoded = Codec.EncodeToArray(Codec.VarUInt32, value);
        Assert.Equal(SevenBitGroups(value), encoded);
        Assert.Equal(value, Codec.Decode(Codec.VarUInt32, encoded));
    }

    [Property]
    public void Int32LE_RoundTrip_AllIntegers(int value)
    {
        byte[] encoded = Codec.EncodeToArray(Codec.Int32LE, value);
        Assert.Equal(LowByteFirst((uint)value, 4), encoded);
        Assert.Equal(value, Codec.Decode(Codec.Int32LE, encoded));
    }

    [Property]
    public void Int64LE_RoundTrip_AllLongs(long value)
    {
        byte[] encoded = Codec.EncodeToArray(Codec.Int64LE, value);
        Assert.Equal(LowByteFirst((ulong)value, 8), encoded);
        Assert.Equal(value, Codec.Decode(Codec.Int64LE, encoded));
    }

    [Property]
    public void Float32_RoundTrip_AllFloats(float value)
    {
        // The bits are compared, so that a NaN and a negative zero keep theirs too.
        byte[] encoded = Codec.EncodeToArray(Codec.Float32LE, value);
        Assert.Equal(LowByteFirst(BitConverter.SingleToUInt32Bits(value), 4), encoded);
        Assert.Equal(BitConverter.SingleToUInt32Bits(value), BitConverter.SingleToUInt32Bits(Codec.Decode(Codec.Float32LE, encoded)));
    }

    [Property]
    public void Float64_RoundTrip_AllDoubles(double value)
    {
        byte[] encoded = Codec.EncodeToArray(Codec.Float64LE, value);
        Assert.Equal(LowByteFirst(BitConverter.DoubleToUInt64Bits(value), 8), encoded);
        Assert.Equal(BitConverter.DoubleToUInt64Bits(value), BitConverter.DoubleToUInt64Bits(Codec.Decode(Codec.Float64LE, encoded)));
    }

    [Property]
    public void Bool_Only0x00And0x01_DecodeSuccessfully(byte value)
    {
        if (value is 0x00 or 0x01)
        {
            bool decoded = Codec.Decode(Codec.Bool, [value]);
            // Just check it doesn't throw
            _ = decoded;
        }
        else
        {
            Assert.Throws<InvalidBooleanException>(() => Codec.Decode(Codec.Bool, [value]));
        }
    }

    [Property]
    public void Utf8String_RoundTrip_AnyString(NonNull<string> nonNullStr)
    {
        string value = nonNullStr.Get;
        // Use LengthPrefixed wrapping Utf8StringRemaining for arbitrary strings
        var codec = Codec.LengthPrefixed(Codec.VarUInt32, Codec.Utf8StringRemaining(), TrailingDataPolicy.Allow);
        byte[] encoded = Codec.EncodeToArray(codec, value);
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(value);
        Assert.Equal([.. SevenBitGroups((uint)utf8.Length), .. utf8], encoded);
        string decoded = Codec.Decode(codec, encoded);
        Assert.Equal(value, decoded);
    }

    [Property(MaxTest = 500)]
    public void VarInt32_ArbitraryBytes_MatchTheFormat(byte[] bytes)
    {
        // Work the answer out from the format: seven bits a byte, lowest first, at most 32 bits, zigzag signed,
        // and no more bytes than the value needs.
        uint raw = 0;
        int length = 0;
        bool complete = false;
        while (!complete && length < bytes.Length && length < 5)
        {
            raw |= (uint)(bytes[length] & 0x7F) << (7 * length);
            complete = bytes[length++] < 0x80;
        }

        if (length == 5 && bytes[4] > 0x0F)
            Assert.Throws<CodecValidationException>(() => Codec.Decode(Codec.VarInt32, bytes));
        else if (!complete)
            Assert.Throws<InsufficientDataException>(() => Codec.Decode(Codec.VarInt32, bytes));
        else if (length > 1 && bytes[length - 1] == 0)
            Assert.Throws<CodecValidationException>(() => Codec.Decode(Codec.VarInt32, bytes));
        else
            Assert.Equal((raw & 1) == 0 ? (int)(raw >> 1) : -(int)(raw >> 1) - 1, Codec.Decode(Codec.VarInt32, bytes[..length]));
    }

    /// <summary>Seven bits in each byte, the lowest first, with the high bit set on all but the last.</summary>
    private static byte[] SevenBitGroups(ulong value)
    {
        var bytes = new List<byte>();
        for (; value >= 0x80; value >>= 7)
            bytes.Add((byte)(value & 0x7F | 0x80));
        bytes.Add((byte)value);
        return [.. bytes];
    }

    private static byte[] LowByteFirst(ulong value, int count)
        => [.. Enumerable.Range(0, count).Select(i => (byte)(value >> (8 * i)))];
}
