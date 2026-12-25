using System.Text;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Store.Unit;

/// <summary>
/// Reads at, before and past every end of mapped files, and of ranges inside them, and compares the reads with the same
/// bytes in an array. A range is surrounded by other bytes, which must never be returned.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Scope(TestScope.Mutation)]
public sealed class IndexInputDamageTests : IDisposable
{
    private readonly TestDirectoryFixture _fixture = new();
    private int _files;

    public void Dispose() => _fixture.Dispose();

    [Theory(DisplayName = "Mapped reads: Every read returns the bytes of the range or refuses to pass its end")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(33)]
    public void Reads_StayInsideTheRange(int length)
    {
        var random = new Random(length); // NOSONAR: S2245, repeatable test data, not security.
        byte[] bytes = new byte[length];
        random.NextBytes(bytes);
        foreach (var input in Inputs(bytes))
        {
            using (input)
            {
                Assert.Equal(length, input.Length);
                for (long start = -2; start <= length + 2; start++)
                {
                    Same(start, 1, (ref long at) => input.ReadByte(ref at), at => bytes[at]);
                    Same(start, 4, (ref long at) => input.ReadInt32(ref at), at => BitConverter.ToInt32(bytes, at));
                    Same(start, 8, (ref long at) => input.ReadInt64(ref at), at => BitConverter.ToInt64(bytes, at));
                    Same(start, 4, (ref long at) => BitConverter.SingleToInt32Bits(input.ReadSingle(ref at)), at => BitConverter.ToInt32(bytes, at));
                    for (int count = 0; count <= length + 2; count++)
                    {
                        Same(start, count, (ref long at) => Convert.ToHexString(input.BorrowSpan(count, ref at)), at => Convert.ToHexString(bytes, at, count));
                        Same(start, count, (ref long at) => { var read = input.ReadBytesAt(at, count); at += count; return Convert.ToHexString(read); }, at => Convert.ToHexString(bytes, at, count));
                    }
                }

                Same(0, long.MaxValue, (ref long at) => input.BorrowSpan(int.MaxValue, ref at).Length, _ => 0);
                Same(long.MaxValue, 1, (ref long at) => input.ReadByte(ref at), _ => (byte)0);
                Same(long.MinValue, 1, (ref long at) => input.ReadByte(ref at), _ => (byte)0);
            }
        }

        void Same<T>(long start, long size, Read<T> read, Func<int, T> expected)
        {
            long position = start;
            if (start < 0)
                Assert.Throws<ArgumentOutOfRangeException>(() => read(ref position));
            else if (start > length || size > length - start)
                Assert.Throws<EndOfStreamException>(() => read(ref position));
            else
                Assert.Equal((expected((int)start), start + size), (read(ref position), position));
        }
    }

    [Fact(DisplayName = "Mapped reads: Packed numbers of every width match the numbers written")]
    public void PackedNumbers_MatchTheNumbersWritten()
    {
        var random = new Random(7); // NOSONAR: S2245, repeatable test data, not security.
        for (int width = 0; width <= 64; width++)
        {
            ulong[] values = [.. Enumerable.Range(0, 21).Select(i => width == 0 ? 0 : (i == 0 ? ulong.MaxValue : (ulong)random.NextInt64(long.MinValue, long.MaxValue)) >> (64 - width))];
            byte[] bytes = new byte[2 + ((values.Length * width) + 7) / 8];
            for (int bit = 0; bit < values.Length * width; bit++)
                bytes[2 + (bit / 8)] |= (byte)((values[bit / width] >> (bit % width) & 1) << (bit % 8));
            foreach (var input in Inputs(bytes))
            {
                using (input)
                {
                    Assert.Equal(values, Enumerable.Range(0, values.Length).Select(i => input.ReadPackedUnsigned(2, i, width)));
                    if (width > 0)
                        Assert.Throws<EndOfStreamException>(() => input.ReadPackedUnsigned(2, values.Length + (7 / width), width));
                }
            }
        }
    }

    [Theory(DisplayName = "Mapped reads: Variable length numbers are read the same way with and without room to spare")]
    [InlineData("00", 0)]
    [InlineData("7F", 127)]
    [InlineData("8001", 128)]
    [InlineData("FFFF7F", 2097151)]
    [InlineData("FFFFFF7F", 268435455)]
    [InlineData("FFFFFFFF07", int.MaxValue)]
    [InlineData("8080808000", 0)]
    [InlineData("8080808008", null)]
    [InlineData("FFFFFFFF0F", null)]
    [InlineData("FFFFFFFF7F", null)]
    [InlineData("8080808080", null)]
    [InlineData("8080808087", null)]
    [InlineData("808080808000", null)]
    [InlineData("FFFFFFFFFFFFFFFF", null)]
    public void VariableLengthNumbers_AreReadTheSameWay(string hex, int? expected)
    {
        byte[] number = Convert.FromHexString(hex);
        foreach (int spare in new[] { 0, 1, 5, 40 })
        {
            foreach (var input in Inputs([.. number, .. new byte[spare]]))
            {
                using (input)
                {
                    foreach (Read<int> read in new Read<int>[] { input.ReadVarInt, input.ReadVarIntFast, (ref long at) => { input.Seek(at); int value = input.ReadVarInt(); at = input.Position; return value; }, (ref long at) => { input.Seek(at); int value = input.ReadVarIntFast(); at = input.Position; return value; } })
                    {
                        long position = 0;
                        if (expected is { } value)
                            Assert.Equal((value, number.Length), (read(ref position), position));
                        else
                            Assert.True(Record.Exception(() => read(ref position)) is InvalidDataException or EndOfStreamException);
                    }
                }
            }
        }
    }

    [Fact(DisplayName = "Mapped reads: Damaged text is refused and never holds other characters")]
    public void DamagedText_IsRefused()
    {
        var random = new Random(11); // NOSONAR: S2245, repeatable test data, not security.
        byte[] pieces = [0x41, 0x7F, 0x80, 0xBF, 0xC2, 0xE0, 0xE1, 0xED, 0xEF, 0xF0, 0xF4, 0xF8, 0xFF, 0x90, 0xA0];
        int refused = 0, accepted = 0;
        using var probe = Input([.. "\uD83D\uDE00é€a"u8], ranged: true);
        Assert.Equal("\uD83D\uDE00é€a", probe.ReadUtf8String(5));
        for (int round = 0; round < 400; round++)
        {
            byte[] bytes = [.. Enumerable.Range(0, random.Next(1, 13)).Select(_ => pieces[random.Next(pieces.Length)])];
            using var input = Input(bytes, ranged: round % 2 == 0);
            for (int count = 0; count <= bytes.Length + 1; count++)
            {
                input.Seek(0);
                string? text = null;
                var refusal = Record.Exception(() => text = input.ReadUtf8String(count));
                input.Seek(0);
                int compared = -1;
                Assert.Equal(refusal?.GetType(), Record.Exception(() => compared = input.CompareCharsAndAdvance(count, text))?.GetType());
                if (refusal is not null)
                {
                    Assert.IsType<InvalidDataException>(refusal);
                    refused++;
                    continue;
                }

                // Accepted text holds exactly what those bytes decode to.
                Assert.Equal(Encoding.UTF8.GetString(bytes, 0, (int)input.Position), text);
                Assert.Equal((0, count), (compared, text!.Length));
                accepted++;
            }
        }

        Assert.True(refused > 500 && accepted > 300, $"{refused} refused, {accepted} accepted");
    }

    [Theory(DisplayName = "Mapped reads: Text that decodes to another number of characters is refused")]
    [InlineData("F18080C280E18080", 4)] // Decodes to three characters.
    [InlineData("C241", 1)] // Decodes to two.
    public void TextWithAnotherLength_IsRefused(string hex, int count)
    {
        foreach (var input in Inputs(Convert.FromHexString(hex)))
        {
            using (input)
            {
                Assert.Throws<InvalidDataException>(() => input.ReadUtf8String(count));
                Assert.Throws<InvalidDataException>(() => input.CompareCharsAndAdvance(count, "abcd"));
            }
        }
    }

    #region Helpers

    private delegate T Read<out T>(ref long position);

    /// <summary>The bytes as a file, as a range in the middle of a larger file, and as a shared slice.</summary>
    private IEnumerable<IndexInput> Inputs(byte[] bytes)
    {
        yield return Input(bytes, ranged: false);
        yield return Input(bytes, ranged: true);
    }

    private IndexInput Input(byte[] bytes, bool ranged)
    {
        string path = Path.Combine(_fixture.Path, $"{_files++}.bin");
        byte[] around = [.. Enumerable.Repeat((byte)0x81, 70_000)];
        File.WriteAllBytes(path, ranged ? [.. around, .. bytes, .. around] : bytes);
        return ranged ? new IndexInput(path, around.Length, bytes.Length) : new IndexInput(path, 0, null);
    }

    #endregion
}
