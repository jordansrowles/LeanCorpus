using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Enums;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;

namespace Rowles.LeanCorpus.Tests.Core.Codecs.CodecKit;

/// <summary>Tests what a failed read reports, and where it leaves its input.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class CodecErrorPlaceTests
{
    // Every message has four bytes that are skipped, then a part with a bad byte in it.
    private static readonly (string Name, ICodec<IReadOnlyList<bool>> Codec, byte[] Message, int BadByte)[] Cases =
    [
        ("no frame", Flags(3), [9, 9, 9, 9, 1, 0, 2], 6),
        ("length", Codec.LengthPrefixed(Codec.VarUInt32, Flags(3)), [9, 9, 9, 9, 3, 1, 0, 2], 7),
        ("fixed frame", Codec.FixedFrame(5, Flags(3), FramePadding.ZeroFill), [9, 9, 9, 9, 1, 2, 0, 0, 0], 5),
        ("padding", Codec.FixedFrame(5, Flags(3), FramePadding.ZeroFill), [9, 9, 9, 9, 1, 0, 0, 0, 7], 8),
        ("version", Versioned(Flags(3)), [9, 9, 9, 9, 1, 3, 0, 0, 2], 8),
        ("length in length", Codec.LengthPrefixed(Codec.VarUInt32, Codec.LengthPrefixed(Codec.VarUInt32, Flags(2))), [9, 9, 9, 9, 3, 2, 1, 2], 7),
        ("length in version", Versioned(Codec.LengthPrefixed(Codec.VarUInt32, Flags(1))), [9, 9, 9, 9, 1, 2, 1, 2], 7),
        ("bytes left over", Codec.LengthPrefixed(Codec.VarUInt32, Flags(1)), [9, 9, 9, 9, 2, 1, 1], 6),
        ("nested bytes left over", Codec.LengthPrefixed(Codec.VarUInt32, Codec.LengthPrefixed(Codec.VarUInt32, Flags(1))), [9, 9, 9, 9, 3, 2, 1, 1], 7),
    ];

    [Theory(DisplayName = "Codec errors: A bad byte is reported at its place in the input, which can be read again")]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(100, 0)]
    [InlineData(0, 1)]
    [InlineData(100, 5)]
    [InlineData(100, 7)]
    public void BadByte_IsReportedAtItsPlace(int bytesBefore, int firstBuffer)
    {
        foreach (var (name, part, message, badByte) in Cases)
        {
            var codec = Codec.Skip(4).Then(part);
            var input = Input(message, bytesBefore, firstBuffer);

            var result = Codec.TryDecode(codec, input);
            Assert.False(result.IsSuccess, name);
            Assert.True(badByte == result.Failure!.ByteOffset, $"{name}: {result.Failure.ByteOffset} for {badByte}");

            var reader = new SequenceReader<byte>(input);
            var context = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
            CodecException? error = null;
            try
            {
                codec.Decode(ref reader, context);
            }
            catch (CodecException exception)
            {
                error = exception;
            }
            Assert.True(error is not null, name);
            Assert.Equal((0, message.Length), (reader.Consumed, reader.Remaining));
            Assert.Equal((string.Empty, 0L, false), (context.CurrentPath, context.ByteOffsetBase, context.InScope));
            Assert.Equal(message, reader.UnreadSequence.ToArray());
        }
    }

    [Fact(DisplayName = "Codec errors: The path names the frame and the element")]
    public void BadByte_IsNamedByItsPath()
    {
        var error = Assert.Throws<InvalidBooleanException>(() => Codec.Decode(Cases[1].Codec, [3, 1, 0, 2]));

        Assert.Equal((3L, "{framed} [2]"), (error.ByteOffset, error.Path));
    }

    private static ICodec<IReadOnlyList<bool>> Flags(int count) => Codec.Bool.Repeat(count);

    private static ICodec<IReadOnlyList<bool>> Versioned(ICodec<IReadOnlyList<bool>> body)
        => Codec.VersionEnvelope<IReadOnlyList<bool>, byte>(Codec.UInt8, Codec.VarUInt32.Map(static length => (long)length, static length => (uint)length),
            static (_, _) => [], Codec.VersionCase<IReadOnlyList<bool>, IReadOnlyList<bool>>((byte)1, "one", body));

    /// <summary>A message that starts part way into an array or, with a first buffer, is split over two arrays.</summary>
    private static ReadOnlySequence<byte> Input(byte[] message, int bytesBefore, int firstBuffer)
    {
        byte[] first = [.. new byte[bytesBefore], .. message[..(firstBuffer == 0 ? message.Length : firstBuffer)]];
        if (firstBuffer == 0)
            return new ReadOnlySequence<byte>(first, bytesBefore, message.Length);

        var start = new Buffer(first, 0);
        var end = new Buffer(message[firstBuffer..], first.Length);
        start.Append(end);
        return new ReadOnlySequence<byte>(start, bytesBefore, end, end.Memory.Length);
    }

    private sealed class Buffer : ReadOnlySequenceSegment<byte>
    {
        internal Buffer(byte[] bytes, long before) => (Memory, RunningIndex) = (bytes, before);

        internal void Append(Buffer next) => Next = next;
    }
}
