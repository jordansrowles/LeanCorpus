using System.Buffers;

namespace Rowles.LeanCorpus.Tests.Core.Codecs.CodecKit;

/// <summary>Frames that follow one another, lists, and limits that hold when writing as they do when reading.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class CodecSequenceAndLimitTests
{
    private static readonly string[] Towns = ["Leeds", "", "Stoke-on-Trent"];

    private static ICodec<string> Name => Codec.LengthPrefixed(Codec.VarUInt32, Codec.Utf8StringRemaining());

    private static ICodec<int> Padded => Codec.FixedFrame(6, Codec.Int32LE);

    [Fact(DisplayName = "Frames that reject trailing data can be repeated")]
    public void Frames_InLists_RoundTrip()
    {
        AssertRoundTrip(Name.Repeat(3), Towns);
        AssertRoundTrip(Name.RepeatPrefixed(Codec.VarUInt32), Towns);
        AssertRoundTrip(Padded.Repeat(3), [1, 2, 3]);
        AssertRoundTrip(Padded.RepeatPrefixed(Codec.VarUInt32), [1, 2, 3]);
    }

    [Fact(DisplayName = "Lists of lists of frames round-trip")]
    public void Frames_InNestedLists_RoundTrip()
    {
        var codec = Name.RepeatPrefixed(Codec.VarUInt32).RepeatPrefixed(Codec.VarUInt32);
        IReadOnlyList<IReadOnlyList<string>> value = [Towns, [], ["York"]];

        IReadOnlyList<IReadOnlyList<string>> decoded = Codec.Decode(codec, Codec.EncodeToArray(codec, value));

        Assert.Equal(value.Select(static row => row.ToArray()), decoded.Select(static row => row.ToArray()));
    }

    [Fact(DisplayName = "A list inside a frame ends where the frame does")]
    public void List_InsideFrame_RejectsTrailingData()
    {
        var codec = Codec.LengthPrefixed(Codec.VarUInt32, Name.RepeatPrefixed(Codec.VarUInt32));
        AssertRoundTrip(codec, Towns);

        // The frame says four bytes: one name of one letter, and one byte that belongs to nothing.
        Assert.Throws<TrailingDataException>(() => Codec.Decode(codec, (byte[])[4, 1, 1, (byte)'A', 0]));
    }

    [Theory(DisplayName = "The last frame of the input still rejects bytes after it")]
    [InlineData(false)]
    [InlineData(true)]
    public void LastFrame_RejectsTrailingData(bool prefixed)
    {
        ICodec<IReadOnlyList<string>> codec = prefixed ? Name.RepeatPrefixed(Codec.VarUInt32) : Name.Repeat(3);
        byte[] bytes = [.. Codec.EncodeToArray(codec, Towns), 0xFF];

        Assert.Throws<TrailingDataException>(() => Codec.Decode(codec, bytes));
    }

    [Fact(DisplayName = "A frame can be followed by a checksum")]
    public void Frame_BeforeChecksum_RoundTrips()
    {
        var codec = Name.WithChecksum(ChecksumAlgorithms.Crc32, ChecksumPlacement.Trailer);

        Assert.Equal("Leeds", Codec.Decode(codec, Codec.EncodeToArray(codec, "Leeds")));
    }

    [Fact(DisplayName = "A decoded list owns an array of its own length")]
    public void DecodedLists_AreExactArrays()
    {
        IReadOnlyList<int> repeated = Codec.Decode(Codec.Int32LE.Repeat(3), new byte[12]);
        IReadOnlyList<int> prefixed = Codec.Decode(Codec.Int32LE.RepeatPrefixed(Codec.VarUInt32), (byte[])[1, 7, 0, 0, 0]);

        Assert.ThrowsAny<SystemException>(() => repeated[3]);
        Assert.ThrowsAny<SystemException>(() => prefixed[1]);
        Assert.Equal([7], prefixed);
    }

    [Fact(DisplayName = "Remaining bytes start where the previous codec stopped")]
    public void RemainingCodecs_FollowOtherCodecs()
    {
        byte[] frame = [6, 1, 0, 0, 0, (byte)'A', (byte)'b'];

        Assert.Equal("Ab", Codec.Decode(AfterNumber(Codec.Utf8StringRemaining()), frame));
        Assert.Equal("Ab"u8.ToArray(), Codec.Decode(AfterNumber(Codec.BytesOwnedRemaining()), frame));
        Assert.Equal("Ab"u8.ToArray(), Codec.Decode(AfterNumber(Codec.BytesBorrowedRemaining()), frame).ToArray());

        static ICodec<T> AfterNumber<T>(ICodec<T> rest)
            => Codec.LengthPrefixed(Codec.VarUInt32, new ThenCodec<int, T>(Codec.Int32LE, rest));
    }

    [Fact(DisplayName = "Codecs refuse to write what their own limits refuse to read")]
    public void Encode_AppliesTheReadLimits()
    {
        var strings = new CodecOptions { MaxStringBytes = 4 };
        var frames = new CodecOptions { MaxFrameBytes = 4 };
        var lists = new CodecOptions { MaxSequenceElements = 2 };

        AssertRefused(Codec.Utf8String(5), "Leeds", strings);
        AssertRefused(Codec.Utf8StringRemaining(), "Leeds", strings);
        AssertRefused(Codec.LengthPrefixed(Codec.VarUInt32, Codec.BytesOwned(5)), new byte[5], frames);
        AssertRefused(Codec.Int32LE.Repeat(3), [1, 2, 3], lists);
        AssertRefused(Codec.Int32LE.RepeatPrefixed(Codec.VarUInt32), [1, 2, 3], lists);
        Assert.Equal(5, Codec.EncodeToArray(Codec.LengthPrefixed(Codec.VarUInt32, Codec.BytesOwned(4)), new byte[4], frames).Length);

        static void AssertRefused<T>(ICodec<T> codec, T value, CodecOptions options)
        {
            var writer = new ArrayBufferWriter<byte>();
            Assert.Throws<LimitExceededException>(() => Codec.Encode(codec, value, writer, options));
            Assert.Equal(0, writer.WrittenCount);
        }
    }

    [Fact(DisplayName = "A scratch buffer never offers more than its limit")]
    public void ScratchBuffer_StaysWithinItsLimit()
    {
        var context = new CodecContext(new CodecOptions { MaxScratchBufferBytes = 100 }, CodecRegistry.Default);
        IScratchBuffer scratch = context.RentScratchBuffer();
        try
        {
            Assert.Equal(100, scratch.GetSpan().Length);
            scratch.Advance(60);
            Assert.Equal(40, scratch.GetMemory(1).Length);
            Assert.Throws<InvalidOperationException>(() => scratch.Advance(41));
            scratch.Advance(40);
            Assert.Throws<LimitExceededException>(() => { scratch.GetSpan(); });
            Assert.Equal(100, scratch.Length);
        }
        finally
        {
            context.ReturnScratchBuffer(scratch);
        }
    }

    private static void AssertRoundTrip<T>(ICodec<IReadOnlyList<T>> codec, T[] value)
        => Assert.Equal(value, Codec.Decode(codec, Codec.EncodeToArray(codec, value)));
}
