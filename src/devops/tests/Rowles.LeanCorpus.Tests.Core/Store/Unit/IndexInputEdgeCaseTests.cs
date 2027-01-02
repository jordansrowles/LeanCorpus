using System.Runtime.InteropServices;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>
/// Edge-case and EOF coverage for <see cref="IndexInput"/> targeting branches
/// not reached by the primary test files:
/// <list type="bullet">
///   <item>EOF throws in ref and non-ref overloads for all primitive readers</item>
///   <item><see cref="IndexInput.ReadVarIntFast()"/> all five unrolled byte-length paths</item>
///   <item>VarInt overflow beyond <see cref="int.MaxValue"/></item>
///   <item>Corrupt/truncated UTF-8 via <c>Utf8ByteCount</c></item>
///   <item>Heap-allocation path for charCount &gt; 256 in <c>ReadUtf8String</c> and <c>CompareCharsAndAdvance</c></item>
///   <item><see cref="IndexInput.Prefetch()"/> on empty and non-empty files</item>
/// </list>
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Scope(TestScope.Mutation)]
public sealed class IndexInputEdgeCaseTests : IDisposable
{
    private readonly string _dir;

    public IndexInputEdgeCaseTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_iie_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    private string WriteBytes(byte[] bytes)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".dat");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    #region ReadByte(ref) EOF

    [Fact(DisplayName = "IndexInput: ReadByte(ref) At EOF Throws EndOfStreamException")]
    public void ReadByte_Ref_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01]);
        using var input = new IndexInput(path);

        long cursor = 1; // already at EOF
        Assert.Throws<EndOfStreamException>(() => input.ReadByte(ref cursor));
    }

    #endregion

    #region ReadSpan EOF

    [Fact(DisplayName = "IndexInput: ReadSpan At EOF Throws EndOfStreamException")]
    public void ReadSpan_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01, 0x02]);
        using var input = new IndexInput(path);

        Assert.Throws<EndOfStreamException>(() => input.ReadSpan(3));
    }

    [Fact(DisplayName = "IndexInput: ReadSpan(ref) At EOF Throws EndOfStreamException")]
    public void ReadSpan_Ref_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01, 0x02]);
        using var input = new IndexInput(path);

        long cursor = 0;
        Assert.Throws<EndOfStreamException>(() => input.ReadSpan(3, ref cursor));
    }

    #endregion

    #region ReadInt32Array EOF

    [Fact(DisplayName = "IndexInput: ReadInt32Array At EOF Throws EndOfStreamException")]
    public void ReadInt32Array_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01, 0x02, 0x03]); // 3 bytes – not enough for one int
        using var input = new IndexInput(path);

        var dest = new int[1];
        Assert.Throws<EndOfStreamException>(() => input.ReadInt32Array(dest, 1));
    }

    [Fact(DisplayName = "IndexInput: ReadInt32Array(ref) At EOF Throws EndOfStreamException")]
    public void ReadInt32Array_Ref_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01, 0x02, 0x03]);
        using var input = new IndexInput(path);

        var dest = new int[1];
        long cursor = 0;
        Assert.Throws<EndOfStreamException>(() => input.ReadInt32Array(dest, 1, ref cursor));
    }

    #endregion

    #region ReadInt64 EOF

    [Fact(DisplayName = "IndexInput: ReadInt64 At EOF Throws EndOfStreamException")]
    public void ReadInt64_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]); // 7 bytes
        using var input = new IndexInput(path);

        Assert.Throws<EndOfStreamException>(() => input.ReadInt64());
    }

    [Fact(DisplayName = "IndexInput: ReadInt64(ref) At EOF Throws EndOfStreamException")]
    public void ReadInt64_Ref_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]);
        using var input = new IndexInput(path);

        long cursor = 0;
        Assert.Throws<EndOfStreamException>(() => input.ReadInt64(ref cursor));
    }

    #endregion

    #region ReadSingle EOF

    [Fact(DisplayName = "IndexInput: ReadSingle At EOF Throws EndOfStreamException")]
    public void ReadSingle_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01, 0x02, 0x03]); // 3 bytes – not enough for a float
        using var input = new IndexInput(path);

        Assert.Throws<EndOfStreamException>(() => input.ReadSingle());
    }

    [Fact(DisplayName = "IndexInput: ReadSingle(ref) At EOF Throws EndOfStreamException")]
    public void ReadSingle_Ref_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01, 0x02, 0x03]);
        using var input = new IndexInput(path);

        long cursor = 0;
        Assert.Throws<EndOfStreamException>(() => input.ReadSingle(ref cursor));
    }

    #endregion

    #region ReadDouble EOF

    [Fact(DisplayName = "IndexInput: ReadDouble At EOF Throws EndOfStreamException")]
    public void ReadDouble_AtEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]);
        using var input = new IndexInput(path);

        Assert.Throws<EndOfStreamException>(() => input.ReadDouble());
    }

    #endregion

    #region ReadLengthPrefixedString EOF

    [Fact(DisplayName = "IndexInput: ReadLengthPrefixedString With No Length Byte Throws EndOfStreamException")]
    public void ReadLengthPrefixedString_EmptyFile_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([]); // empty
        using var input = new IndexInput(path);

        Assert.Throws<EndOfStreamException>(() => input.ReadLengthPrefixedString());
    }

    [Fact(DisplayName = "IndexInput: ReadLengthPrefixedString Body Truncated Throws EndOfStreamException")]
    public void ReadLengthPrefixedString_BodyTruncated_ThrowsEndOfStreamException()
    {
        // Length prefix = 5 (single byte 0x05), followed by only 2 body bytes.
        var path = WriteBytes([0x05, 0x41, 0x42]);
        using var input = new IndexInput(path);

        Assert.Throws<EndOfStreamException>(() => input.ReadLengthPrefixedString());
    }

    [Fact(DisplayName = "IndexInput: ReadLengthPrefixedString(ref) With No Length Byte Throws EndOfStreamException")]
    public void ReadLengthPrefixedString_Ref_EmptyFile_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([]);
        using var input = new IndexInput(path);

        long cursor = 0;
        Assert.Throws<EndOfStreamException>(() => input.ReadLengthPrefixedString(ref cursor));
    }

    [Fact(DisplayName = "IndexInput: ReadLengthPrefixedString(ref) Body Truncated Throws EndOfStreamException")]
    public void ReadLengthPrefixedString_Ref_BodyTruncated_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x05, 0x41, 0x42]);
        using var input = new IndexInput(path);

        long cursor = 0;
        Assert.Throws<EndOfStreamException>(() => input.ReadLengthPrefixedString(ref cursor));
    }

    #endregion

    #region ReadUtf8String

    [Theory(DisplayName = "IndexInput: ReadUtf8String Reads Text Of Any Length")]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(5_000)]
    public void ReadUtf8String_ReadsTextOfAnyLength(int length)
    {
        string text = string.Concat(Enumerable.Range(0, length).Select(static i => (char)('A' + (i % 26))));
        using var input = new IndexInput(WriteBytes([.. System.Text.Encoding.UTF8.GetBytes(text), 0x7F]));

        Assert.Equal(text, input.ReadUtf8String(length));
        Assert.Equal(0x7F, input.ReadByte());
    }

    #endregion

    #region ReadUtf8String 3-byte and 4-byte UTF-8 sequences

    [Fact(DisplayName = "IndexInput: ReadUtf8String Three-Byte UTF-8 Sequence Decodes Correctly")]
    public void ReadUtf8String_ThreeByteSequence_DecodesCorrectly()
    {
        // U+20AC = € = 0xE2 0x82 0xAC
        var path = WriteBytes([0xE2, 0x82, 0xAC]);
        using var input = new IndexInput(path);

        string result = input.ReadUtf8String(1);
        Assert.Equal("€", result);
    }

    [Fact(DisplayName = "IndexInput: ReadUtf8String Four-Byte UTF-8 Sequence Decodes Correctly")]
    public void ReadUtf8String_FourByteSequence_DecodesCorrectly()
    {
        // U+1F600 = 😀 = 0xF0 0x9F 0x98 0x80 (2 UTF-16 chars / surrogates)
        var path = WriteBytes([0xF0, 0x9F, 0x98, 0x80]);
        using var input = new IndexInput(path);

        string result = input.ReadUtf8String(2); // charCount=2 for a surrogate pair
        Assert.Equal("😀", result);
    }

    #endregion

    #region CompareCharsAndAdvance

    [Theory(DisplayName = "IndexInput: CompareCharsAndAdvance Compares Text Of Any Length")]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(5_000)]
    public void CompareCharsAndAdvance_ComparesTextOfAnyLength(int length)
    {
        string text = string.Concat(Enumerable.Range(0, length).Select(static i => (char)('A' + (i % 26))));
        var path = WriteBytes([.. System.Text.Encoding.UTF8.GetBytes(text), 0x7F]);

        Assert.Equal(0, Compare(text));
        Assert.True(Compare(text[..^1] + '~') < 0, "The last character sorts before '~'.");
        Assert.True(Compare(text[..^1] + ' ') > 0, "The last character sorts after a space.");

        int Compare(string other)
        {
            using var input = new IndexInput(path);
            int result = input.CompareCharsAndAdvance(length, other);
            Assert.Equal(0x7F, input.ReadByte());
            return result;
        }
    }

    #endregion

    #region Corrupt UTF-8 via Utf8ByteCount

    [Fact(DisplayName = "IndexInput: ReadUtf8String Truncated Two-Byte Sequence Throws InvalidDataException")]
    public void ReadUtf8String_TruncatedTwoByteSequence_ThrowsInvalidDataException()
    {
        // Only the first byte of a 2-byte sequence; seqLen=2 > remaining=1.
        var path = WriteBytes([0xC3]);
        using var input = new IndexInput(path);

        Assert.Throws<InvalidDataException>(() => input.ReadUtf8String(1));
    }

    [Fact(DisplayName = "IndexInput: ReadUtf8String All Bytes Consumed Before All Chars Read Throws InvalidDataException")]
    public void ReadUtf8String_AllBytesConsumedBeforeCharsRead_ThrowsInvalidDataException()
    {
        // 0xC3 0xA9 = é (1 char). Asking for 2 chars causes bytes >= maxBytes on second iteration.
        var path = WriteBytes([0xC3, 0xA9]);
        using var input = new IndexInput(path);

        Assert.Throws<InvalidDataException>(() => input.ReadUtf8String(2));
    }

    [Fact(DisplayName = "IndexInput: ReadUtf8String ASCII In Slow Path Then BytesExhausted Throws InvalidDataException")]
    public void ReadUtf8String_AsciiInSlowPath_BytesExhausted_ThrowsInvalidDataException()
    {
        // charCount(2) > maxBytes(1) bypasses fast path. ASCII slow branch runs once,
        // then bytes >= maxBytes → ThrowCorruptUtf8.
        var path = WriteBytes([0x41]); // 'A'
        using var input = new IndexInput(path);

        Assert.Throws<InvalidDataException>(() => input.ReadUtf8String(2));
    }

    #endregion

    #region ReadVarInt EOF and overflow

    [Fact(DisplayName = "IndexInput: ReadVarInt Mid-Decode EOF Throws EndOfStreamException")]
    public void ReadVarInt_MidDecodeEof_ThrowsEndOfStreamException()
    {
        // 0x80 = continuation bit set; next byte read hits EOF.
        var path = WriteBytes([0x80]);
        using var input = new IndexInput(path);

        Assert.Throws<EndOfStreamException>(() => input.ReadVarInt());
    }

    [Fact(DisplayName = "IndexInput: ReadVarInt Result Exceeds Int32 Range Throws InvalidDataException")]
    public void ReadVarInt_ExceedsInt32Range_ThrowsInvalidDataException()
    {
        // Encodes uint 0x80000000 (= int.MaxValue + 1) as 5-byte VarInt.
        // p[4] = 0x08: (8 & 0x7F) << 28 = 0x80000000 > int.MaxValue.
        var path = WriteBytes([0x80, 0x80, 0x80, 0x80, 0x08]);
        using var input = new IndexInput(path);

        Assert.Throws<InvalidDataException>(() => input.ReadVarInt());
    }

    [Fact(DisplayName = "IndexInput: ReadVarInt(ref) Mid-Decode EOF Throws EndOfStreamException")]
    public void ReadVarInt_Ref_MidDecodeEof_ThrowsEndOfStreamException()
    {
        var path = WriteBytes([0x80]);
        using var input = new IndexInput(path);

        long cursor = 0;
        Assert.Throws<EndOfStreamException>(() => input.ReadVarInt(ref cursor));
    }

    [Fact(DisplayName = "IndexInput: ReadVarInt(ref) Result Exceeds Int32 Range Throws InvalidDataException")]
    public void ReadVarInt_Ref_ExceedsInt32Range_ThrowsInvalidDataException()
    {
        var path = WriteBytes([0x80, 0x80, 0x80, 0x80, 0x08]);
        using var input = new IndexInput(path);

        long cursor = 0;
        Assert.Throws<InvalidDataException>(() => input.ReadVarInt(ref cursor));
    }

    #endregion

    #region ReadVarIntFast

    [Theory(DisplayName = "IndexInput: ReadVarIntFast Reads What ReadVarInt Reads, Also At The End Of The File")]
    [InlineData(0)]
    [InlineData(42)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(300)]
    [InlineData(16_383)]
    [InlineData(16_384)]
    [InlineData(2_097_151)]
    [InlineData(2_097_152)]
    [InlineData(268_435_455)]
    [InlineData(268_435_456)]
    [InlineData(int.MaxValue)]
    public void ReadVarIntFast_ReadsWhatReadVarIntReads(int value)
    {
        byte[] encoded = EncodeVarInt(value);
        foreach (int following in new[] { 0, 1, 4, 5 })
        {
            using var input = new IndexInput(WriteBytes([.. encoded, .. new byte[following]]));
            long plain = 0;
            long fast = 0;

            Assert.Equal(value, input.ReadVarInt(ref plain));
            Assert.Equal(value, input.ReadVarIntFast(ref fast));
            Assert.Equal(encoded.Length, plain);
            Assert.Equal(encoded.Length, fast);

            Assert.Equal(value, input.ReadVarIntFast());
            Assert.Equal(encoded.Length, input.Position);
        }
    }

    [Theory(DisplayName = "IndexInput: ReadVarIntFast Cut Off At The End Of The File Throws")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ReadVarIntFast_CutOffAtTheEndOfTheFile_Throws(int bytes)
    {
        using var input = new IndexInput(WriteBytes([.. Enumerable.Repeat((byte)0x80, bytes)]));
        long cursor = 0;

        Assert.Throws<EndOfStreamException>(() => input.ReadVarIntFast(ref cursor));
        Assert.Throws<EndOfStreamException>(() => input.ReadVarIntFast());
    }

    #endregion

    #region Prefetch

    [Fact(DisplayName = "IndexInput: Prefetch On Empty File Does Not Throw")]
    public void Prefetch_EmptyFile_DoesNotThrow()
    {
        var path = WriteBytes([]);
        using var input = new IndexInput(path);
        input.Prefetch();
        Assert.Throws<EndOfStreamException>(() => input.ReadByte());
    }

    [Fact(DisplayName = "IndexInput: Prefetch On Non-Empty File Does Not Throw")]
    public void Prefetch_NonEmptyFile_DoesNotThrow()
    {
        var path = WriteBytes([0x01, 0x02, 0x03, 0x04]);
        using var input = new IndexInput(path);
        input.Seek(2);
        input.Prefetch();
        Assert.Equal(3, input.ReadByte());
    }

    private static byte[] EncodeVarInt(int value)
    {
        var bytes = new List<byte>();
        uint rest = (uint)value;
        for (; rest >= 0x80; rest >>= 7)
            bytes.Add((byte)(rest | 0x80));
        bytes.Add((byte)rest);
        return [.. bytes];
    }

    #endregion
}
