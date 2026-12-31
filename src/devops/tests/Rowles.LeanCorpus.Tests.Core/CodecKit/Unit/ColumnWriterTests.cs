using System.Buffers;
using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>The parts that flushing and merging write columns with, each compared with a slower way of doing the same.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class ColumnWriterTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Fact(DisplayName = "Packed numbers: every width and length can be read back bit by bit")]
    public void PackedNumbers_ReadBackBitByBit()
    {
        var random = new Random(19); // NOSONAR: S2245, repeatable test data.
        for (int width = 0; width <= 64; width++)
        {
            foreach (int count in (int[])[1, 2, 3, 63, 64, 65, 129, 600])
            {
                ulong mask = width == 64 ? ulong.MaxValue : (1UL << width) - 1;
                long lowest = width == 64 ? long.MinValue : random.NextInt64(long.MinValue, long.MaxValue - (long)(mask >> 1)) >> 1;
                var values = Enumerable.Range(0, count).Select(_ => (long)((ulong)lowest + ((ulong)random.NextInt64(long.MinValue, long.MaxValue) & mask))).ToArray();
                values[random.Next(count)] = lowest;
                values[random.Next(count)] = (long)((ulong)lowest + mask);

                Assert.Equal(values, ReadBitByBit(values));
            }
        }
    }

    private static long[] ReadBitByBit(long[] values)
    {
        var writer = new ArrayBufferWriter<byte>();
        PackedNumberWriter.Write(writer, values);
        var written = writer.WrittenSpan;
        long min = BinaryPrimitives.ReadInt64LittleEndian(written);
        int bits = written[sizeof(long)];
        var packed = written[(sizeof(long) + 1)..];
        Assert.Equal(values.Min(), min);
        Assert.Equal((values.Length * (long)bits + 7) / 8, packed.Length);

        var read = new long[values.Length];
        for (int i = 0; i < read.Length; i++)
        {
            ulong difference = 0;
            for (int bit = 0; bit < bits; bit++)
            {
                long at = i * (long)bits + bit;
                difference |= (ulong)((packed[(int)(at / 8)] >> (int)(at % 8)) & 1) << bit;
            }

            read[i] = (long)((ulong)min + difference);
        }

        return read;
    }

    [Fact(DisplayName = "Packed numbers: a column without values has a minimum of zero and no bits")]
    public void PackedNumbers_WithoutValues()
    {
        var writer = new ArrayBufferWriter<byte>();
        PackedNumberWriter.Write(writer, ReadOnlySpan<double>.Empty);
        Assert.Equal(new byte[sizeof(long) + 1], writer.WrittenSpan.ToArray());
    }

    [Fact(DisplayName = "Several values: documents can be added in any order")]
    public void MultiValueColumn_TakesDocumentsInAnyOrder()
    {
        var column = new MultiValueColumn<long>(5);
        ((long[])[9, 3, 6]).CopyTo(column.Add(3, 3));
        ((long[])[4]).CopyTo(column.Add(0, 1));
        ((long[])[8, 7]).CopyTo(column.Add(1, 2));

        Assert.Equal(6, column.ValueCount);
        Assert.Equal([9, 3, 6], column[3].ToArray());
        Assert.Empty(column[2].ToArray());

        var (starts, values) = column.Flatten(sort: true);
        Assert.Equal([0, 1, 3, 3, 6, 6], starts);
        Assert.Equal([4, 7, 8, 3, 6, 9], values);
        Assert.Equal([4, 8, 7, 9, 3, 6], column.Flatten(sort: false).Values);
    }

    [Fact(DisplayName = "Present documents: listed once each, in rising order")]
    public void DocumentPresence_ListsDocumentsInOrder()
    {
        var presence = new DocumentPresence(200);
        foreach (int documentId in (int[])[199, 64, 0, 63, 64, 128])
            presence.Add(documentId);

        Assert.Equal(5, presence.Count);
        Assert.Equal([0, 63, 64, 128, 199], presence);
    }

    [Fact(DisplayName = "Number points: copying gives documents their new numbers and leaves out the deleted ones")]
    public void NumericIndex_CopyGivesNewNumbers()
    {
        string path = Path.Combine(fixture.Path, "copy.num"), copied = Path.Combine(fixture.Path, "copied.num");
        var documents = Enumerable.Range(0, 700).ToDictionary(static docId => docId, static docId => docId % 9 == 0 ? double.NaN : docId / 8d);
        NumericIndexCodec.WriteDouble(path, new Dictionary<string, Dictionary<int, double>> { ["price"] = documents, ["gone"] = new() { [1] = 5 } });

        // The last documents are not in the map, which happens when a file has more than its segment.
        int[] map = [.. Enumerable.Range(0, 690).Select(static docId => docId % 5 == 1 ? -1 : 1000 - docId)];
        var target = new Dictionary<string, List<(double Value, int DocId)>>();
        Assert.Equal(["price", "gone"], NumericIndexCodec.CopyDouble(new IndexInput(path), map, target));
        Assert.Empty(target["gone"]);
        Assert.Equal(
            documents.Where(entry => entry.Key < 690 && entry.Key % 5 != 1).Select(static entry => (entry.Value, 1000 - entry.Key)),
            target["price"]);

        NumericIndexCodec.WriteDouble(copied, target);
        Assert.Equal(target["price"].ToDictionary(static point => point.DocId, static point => point.Value), NumericIndexCodec.ReadDouble(new IndexInput(copied))["price"]);
    }

    [Theory(DisplayName = "Number points: copying refuses a damaged count")]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public void NumericIndex_CopyRefusesDamagedCount(int count)
    {
        string path = Path.Combine(fixture.Path, $"damaged_{count}.numl");
        using (var output = new IndexOutput(path))
        {
            output.WriteInt32(1);
            output.WriteString("count");
            output.WriteInt32(count);
            output.WriteInt32(0);
            output.WriteInt64(7);
            output.WriteInt32(1);
            output.WriteInt64(8);
        }

        Assert.Throws<InvalidDataException>(() => NumericIndexCodec.CopyInt64(new IndexInput(path), [0, 1], []));
    }
}
