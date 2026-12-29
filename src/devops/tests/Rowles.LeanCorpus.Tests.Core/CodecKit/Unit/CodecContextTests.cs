using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Enums;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;

namespace Rowles.LeanCorpus.Tests.Core.Codecs.CodecKit;
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class CodecContextTests
{
    [Fact(DisplayName = "PopPath invalidates the cached current path")]
    public void CodecContext_PopPath_InvalidatesCurrentPathCache()
    {
        var context = new CodecContext(CodecOptions.Default, CodecRegistry.Default);

        using (context.PushPath("{outer}"))
        {
            Assert.Equal("{outer}", context.CurrentPath);

            using (context.PushPath("{inner}"))
            {
                Assert.Equal("{outer} {inner}", context.CurrentPath);
            }

            Assert.Equal("{outer}", context.CurrentPath);
        }

        Assert.Empty(context.CurrentPath);
    }

    [Fact(DisplayName = "Checkpoint and Rewind restore reader position")]
    public void Checkpoint_Rewind_RestoresPosition()
    {
        // Decode a sequence: u8=1, u8=2. Read first, checkpoint, read second, rewind, read second again.
        byte[] data = [0x01, 0x02];
        var seq = new ReadOnlySequence<byte>(data);
        var reader = new SequenceReader<byte>(seq);
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);

        byte first = Codec.UInt8.Decode(ref reader, ctx);
        Assert.Equal(1, first);

        var checkpoint = ctx.Checkpoint(ref reader);
        byte second = Codec.UInt8.Decode(ref reader, ctx);
        Assert.Equal(2, second);

        ctx.Rewind(ref reader, checkpoint);
        Assert.Equal(1L, reader.Consumed);
        Assert.Equal(seq.Length, reader.Sequence.Length);
        byte secondAgain = Codec.UInt8.Decode(ref reader, ctx);
        Assert.Equal(2, secondAgain);
    }

    public static TheoryData<string, byte[], CodecErrorCode> RejectedPrimitiveInputs => new()
    {
        { "Bool", [0x02], CodecErrorCode.InvalidBoolean },
        { "Bool", [0xFF], CodecErrorCode.InvalidBoolean },
        { "Utf8String", [0x61, 0xFF, 0x62], CodecErrorCode.InvalidUtf8 },
        { "Utf8BytesOwned", [0xC3, 0x28, 0x61], CodecErrorCode.InvalidUtf8 },
        { "Magic", [0x01, 0x02, 0x04], CodecErrorCode.MagicMismatch },
        { "Padding", [0xAA, 0xAA, 0x00], CodecErrorCode.InvalidPadding },
    };

    // Replays from #126, for example {"Kind":"Overwrite","Offset":1,"Length":1,"Payload":"/w=="} against Codec.Bool.
    [Theory(DisplayName = "A rejected primitive leaves the reader before the value")]
    [MemberData(nameof(RejectedPrimitiveInputs))]
    public void RejectedPrimitive_LeavesReaderInPlace(string codec, byte[] value, CodecErrorCode expected)
    {
        byte[] data = [0x42, .. value];
        var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(data));
        reader.Advance(1);
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);

        CodecException? ex = null;
        try
        {
            switch (codec)
            {
                case "Bool": Codec.Bool.Decode(ref reader, ctx); break;
                case "Utf8String": Codec.Utf8String(3).Decode(ref reader, ctx); break;
                case "Utf8BytesOwned": Codec.Utf8BytesOwned(3).Decode(ref reader, ctx); break;
                case "Magic": Codec.Magic(1, 2, 3).Decode(ref reader, ctx); break;
                case "Padding": Codec.Padding(3, 0xAA).Decode(ref reader, ctx); break;
            }
        }
        catch (CodecException error) { ex = error; }

        Assert.Equal(expected, ex?.ErrorCode);
        Assert.Equal(1L, reader.Consumed);
        Assert.Equal(value, reader.UnreadSequence.ToArray());
    }

    [Fact(DisplayName = "Invalid UTF-8 in a delimited remainder leaves the reader and scope in place")]
    public void RejectedUtf8Remainder_LeavesReaderInPlace()
    {
        var codec = Codec.LengthPrefixed(Codec.VarUInt32, Codec.Utf8StringRemaining());
        Assert.Throws<InvalidUtf8Exception>(() => Codec.Decode(codec, new byte[] { 2, 0xC3, 0x28 }));
        byte[] data = [2, 0xC3, 0x28];
        var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(data));
        var ctx = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        try { codec.Decode(ref reader, ctx); }
        catch (InvalidUtf8Exception) { }
        Assert.Equal(0L, reader.Consumed);
    }

    [Fact(DisplayName = "Nested scopes: delimited decode within delimited decode")]
    public void NestedScopes_WorkCorrectly()
    {
        var innerCodec = Codec.LengthPrefixed(Codec.VarUInt32, Codec.BytesOwnedRemaining(), TrailingDataPolicy.Allow);
        var outerCodec = Codec.LengthPrefixed(Codec.VarUInt32, innerCodec, TrailingDataPolicy.Allow);

        Assert.Equal([7, 8], Codec.Decode(outerCodec, [3, 2, 7, 8]));
        // The inner value claims more than the outer one holds, although the bytes are there.
        Assert.ThrowsAny<CodecException>(() => Codec.Decode(outerCodec, [3, 4, 7, 8, 9, 10]));
    }

    [Fact(DisplayName = "MaxNestingDepth exceeded throws DepthExceeded")]
    public void MaxNestingDepth_Exceeded_Throws()
    {
        var opts = new CodecOptions { MaxNestingDepth = 1 };
        // Chain two LengthPrefixed codecs to reach depth 2
        var inner = Codec.LengthPrefixed(Codec.VarUInt32, Codec.BytesOwnedRemaining(), TrailingDataPolicy.Allow);
        var outer = Codec.LengthPrefixed(Codec.VarUInt32, inner, TrailingDataPolicy.Allow);

        byte[] payload = [0x01, 0x02];
        byte[] data = new byte[2 + payload.Length];
        data[0] = (byte)payload.Length;
        data[1] = payload[0];
        data[2] = payload[1];

        var ex = Assert.Throws<LimitExceededException>(() =>
            Codec.Decode(outer, data, options: opts));

        Assert.Equal(CodecErrorCode.DepthExceeded, ex.ErrorCode);
        Assert.Equal("MaxNestingDepth", ex.LimitName);
    }

    [Fact(DisplayName = "Trailing data with Reject policy throws TrailingDataException")]
    public void TrailingData_PolicyReject_Throws()
    {
        // LengthPrefixed with reject should throw if extra bytes follow
        var codec = Codec.LengthPrefixed(Codec.VarUInt32, Codec.BytesOwnedRemaining(), TrailingDataPolicy.Reject);

        // 1 byte length says 2, but we provide 3 bytes of data
        byte[] data = [0x02, 0xAA, 0xBB, 0xCC];

        var ex = Assert.Throws<TrailingDataException>(() => Codec.Decode(codec, data));

        Assert.Equal(CodecErrorCode.TrailingData, ex.ErrorCode);
        Assert.Equal(1, ex.TrailingBytes);

        // So does a body that holds more than its value.
        var withinBody = Codec.LengthPrefixed(Codec.VarUInt32, Codec.UInt8, TrailingDataPolicy.Reject);
        Assert.Equal(0xAA, Codec.Decode(withinBody, [0x01, 0xAA]));
        Assert.Equal(1, Assert.Throws<TrailingDataException>(() => Codec.Decode(withinBody, [0x02, 0xAA, 0xBB])).TrailingBytes);
    }

    [Fact(DisplayName = "Trailing data with Ignore policy succeeds")]
    public void TrailingData_PolicyIgnore_Succeeds()
    {
        var codec = Codec.LengthPrefixed(Codec.VarUInt32, Codec.BytesOwnedRemaining(), TrailingDataPolicy.Allow);

        byte[] data = [0x02, 0xAA, 0xBB, 0xCC]; // extra byte at end
        byte[] result = Codec.Decode(codec, data);

        Assert.Equal(new byte[] { 0xAA, 0xBB }, result);
    }

    [Fact(DisplayName = "FixedFrame nested exceeds MaxNestingDepth")]
    public void FixedFrame_Nested_Exceeded_Throws()
    {
        var opts = new CodecOptions { MaxNestingDepth = 1 };
        // Chain two FixedFrame codecs to reach depth 2
        var inner = Codec.FixedFrame(1, Codec.UInt8, FramePadding.ZeroFill, TrailingDataPolicy.Allow);
        var outer = Codec.FixedFrame(2, inner, FramePadding.ZeroFill, TrailingDataPolicy.Allow);

        // Encode: outer frame is 2 bytes, inner UInt8=42 + 1 pad byte
        byte[] encoded = Codec.EncodeToArray(outer, (byte)42);

        var ex = Assert.Throws<LimitExceededException>(() =>
            Codec.Decode(outer, encoded, options: opts));

        Assert.Equal(CodecErrorCode.DepthExceeded, ex.ErrorCode);
        Assert.Equal("MaxNestingDepth", ex.LimitName);
    }

    [Fact(DisplayName = "Record nested exceeds MaxNestingDepth")]
    public void Record_Nested_Exceeded_Throws()
    {
        var opts = new CodecOptions { MaxNestingDepth = 1 };

        var innerRecord = Codec.Record<byte>()
            .Field("value", v => v, Codec.UInt8)
            .Build<byte>(v => v);

        var outerRecord = Codec.Record<byte>()
            .Field("inner", v => v, innerRecord)
            .Build<byte>(v => v);

        byte[] encoded = Codec.EncodeToArray(outerRecord, (byte)99);

        var ex = Assert.Throws<LimitExceededException>(() =>
            Codec.Decode(outerRecord, encoded, options: opts));

        Assert.Equal(CodecErrorCode.DepthExceeded, ex.ErrorCode);
        Assert.Equal("MaxNestingDepth", ex.LimitName);
    }

    [Fact(DisplayName = "Choice nested exceeds MaxNestingDepth")]
    public void Choice_Nested_Exceeded_Throws()
    {
        var opts = new CodecOptions { MaxNestingDepth = 1 };

        var innerChoice = Codec.Choice<byte, byte>(
            Codec.UInt8,
            Codec.Case<byte, byte>((byte)42, "answer", Codec.UInt8));

        var outerChoice = Codec.Choice<byte, byte>(
            Codec.UInt8,
            Codec.Case<byte, byte>((byte)1, "inner", innerChoice));

        byte[] encoded = Codec.EncodeToArray(outerChoice, (byte)42);

        var ex = Assert.Throws<LimitExceededException>(() =>
            Codec.Decode(outerChoice, encoded, options: opts));

        Assert.Equal(CodecErrorCode.DepthExceeded, ex.ErrorCode);
        Assert.Equal("MaxNestingDepth", ex.LimitName);
    }
}
