using System.Buffers;
using Rowles.LeanCorpus.Codecs.ShapeDocValues;
using Rowles.LeanCorpus.Search.Spatial.Internal;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>The buffer that collects the shapes of one field before they are written.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class ShapeDocValuesFieldBufferTests
{
    private const int Size = ShapePrimitiveCodec.PackedValueLength;

    [Fact(DisplayName = "Shape buffer: Needs a name and a shape field")]
    public void Construction_IsChecked()
    {
        Assert.Throws<ArgumentNullException>(() => new ShapeDocValuesFieldBuffer(null!, SpatialFieldKind.GeoShape));
        Assert.Throws<ArgumentException>(() => new ShapeDocValuesFieldBuffer(" ", SpatialFieldKind.GeoShape));
        foreach (var kind in Enum.GetValues<SpatialFieldKind>())
        {
            if (kind is SpatialFieldKind.GeoShape or SpatialFieldKind.XYShape)
            {
                using var buffer = new ShapeDocValuesFieldBuffer("place", kind);
                Assert.Equal(("place", kind, false), (buffer.FieldName, buffer.Kind, buffer.UsesRawRecords));
            }
            else
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => new ShapeDocValuesFieldBuffer("place", kind));
            }
        }
    }

    [Fact(DisplayName = "Shape buffer: Several values of a document are kept together, in order")]
    public void Values_AreKeptPerDocument()
    {
        using var buffer = new ShapeDocValuesFieldBuffer("place", SpatialFieldKind.GeoShape);
        buffer.AppendValue(2, 0, Primitives(1, 2));
        buffer.AppendValue(2, 1, Primitives(3));
        buffer.AppendValue(7, 0, Primitives(4));

        Assert.Equal([(2, 3, 2u), (7, 1, 1u)], buffer.Records.Select(static record => (record.DocumentId, record.PrimitiveCount, record.ValueCount)));
        Assert.Equal(Primitives(1, 2, 3), buffer.GetPrimitives(buffer.Records[0]).ToArray());
        Assert.Equal(Primitives(4), buffer.GetPrimitives(buffer.Records[1]).ToArray());
        Assert.Throws<InvalidOperationException>(() => buffer.GetRawRecord(0));
        Assert.True(buffer.AllocatedBytes >= 4 * Size);
    }

    [Fact(DisplayName = "Shape buffer: A value that does not follow the last one is refused and not kept")]
    public void Values_OutOfOrder_AreRefused()
    {
        using var buffer = new ShapeDocValuesFieldBuffer("place", SpatialFieldKind.XYShape);
        Assert.Throws<InvalidDataException>(() => buffer.AppendValue(4, 1, Primitives(9)));
        buffer.AppendValue(4, 0, Primitives(1));

        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AppendValue(-1, 0, Primitives(9)));
        Assert.Throws<ArgumentException>(() => buffer.AppendValue(5, 0, []));
        Assert.Throws<ArgumentException>(() => buffer.AppendValue(5, 0, new byte[Size + 1]));
        Assert.Throws<InvalidOperationException>(() => buffer.AppendValue(3, 0, Primitives(9)));
        Assert.Throws<InvalidDataException>(() => buffer.AppendValue(4, 0, Primitives(9)));
        Assert.Throws<InvalidDataException>(() => buffer.AppendValue(4, 2, Primitives(9)));
        Assert.Throws<InvalidDataException>(() => buffer.AppendValue(5, 1, Primitives(9)));
        Assert.Throws<InvalidOperationException>(() => buffer.AppendRawRecord(5, 1, 1, new byte[72]));

        Assert.Equal(new ShapeDocValuesRecord(4, 0, 1, 1), Assert.Single(buffer.Records));
        buffer.AppendValue(4, 1, Primitives(2));
        Assert.Equal(Primitives(1, 2), buffer.GetPrimitives(buffer.Records[0]).ToArray());
    }

    [Fact(DisplayName = "Shape buffer: Whole records are kept as they are, and not mixed with values")]
    public void RawRecords_AreKept()
    {
        using var buffer = new ShapeDocValuesFieldBuffer("place", SpatialFieldKind.GeoShape);
        byte[] first = Raw(1), second = Raw(2);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AppendRawRecord(-1, 1, 1, first));
        Assert.Throws<ArgumentException>(() => buffer.AppendRawRecord(1, 0, 1, first));
        Assert.Throws<ArgumentException>(() => buffer.AppendRawRecord(1, 1, 0, first));
        Assert.Throws<ArgumentException>(() => buffer.AppendRawRecord(1, 1, 1, first.AsSpan(0, 71)));
        Assert.False(buffer.UsesRawRecords);

        buffer.AppendRawRecord(1, 2, 5, first);
        Assert.Throws<InvalidOperationException>(() => buffer.AppendRawRecord(1, 1, 1, second));
        Assert.Throws<InvalidOperationException>(() => buffer.AppendRawRecord(0, 1, 1, second));
        buffer.AppendRawRecord(3, 1, 1, second);
        byte[] kept = [.. first];
        first[0] ^= 0xFF;

        Assert.True(buffer.UsesRawRecords);
        Assert.Equal([new ShapeDocValuesRecord(1, 0, 5, 2), new ShapeDocValuesRecord(3, 0, 1, 1)], buffer.Records);
        Assert.Equal(kept, buffer.GetRawRecord(0).ToArray());
        Assert.Equal(second, buffer.GetRawRecord(1).ToArray());
        Assert.Throws<InvalidOperationException>(() => buffer.GetRawRecord(2));
        Assert.Throws<InvalidOperationException>(() => buffer.GetRawRecord(-1));
        Assert.Throws<InvalidOperationException>(() => buffer.GetPrimitives(buffer.Records[0]));
        Assert.Throws<InvalidOperationException>(() => buffer.AppendValue(9, 0, Primitives(1)));
        Assert.True(buffer.AllocatedBytes >= first.Length + second.Length);
    }

    [Theory(DisplayName = "Shape buffer: Sorting the documents moves each shape along with its document")]
    [InlineData(false)]
    [InlineData(true)]
    public void Remap_KeepsShapesWithTheirDocuments(bool raw)
    {
        const int documents = 200;
        var random = new Random(20261230); // NOSONAR: S2245, repeatable test data.
        int[] newPlaces = [.. Enumerable.Range(0, documents)];
        random.Shuffle(newPlaces);
        int[] withShapes = [.. Enumerable.Range(0, documents).Where(_ => random.Next(3) > 0)];
        using var buffer = new ShapeDocValuesFieldBuffer("place", SpatialFieldKind.GeoShape);
        foreach (int document in withShapes)
            Append(buffer, raw, document);

        buffer.RemapDocumentIds(newPlaces);

        Assert.Equal(withShapes.Select(document => newPlaces[document]).Order(), buffer.Records.Select(static record => record.DocumentId));
        for (int i = 0; i < buffer.Records.Count; i++)
        {
            int document = Array.IndexOf(newPlaces, buffer.Records[i].DocumentId);
            Assert.Equal(raw ? Raw(document) : Primitives(document), (raw ? buffer.GetRawRecord(i) : buffer.GetPrimitives(buffer.Records[i])).ToArray());
            Assert.Equal((1, 1u), (buffer.Records[i].PrimitiveCount, buffer.Records[i].ValueCount));
        }
    }

    [Theory(DisplayName = "Shape buffer: A new order that loses or doubles a document is refused")]
    [InlineData(false)]
    [InlineData(true)]
    public void Remap_ToAnImpossibleOrder_IsRefused(bool raw)
    {
        using var tooShort = new ShapeDocValuesFieldBuffer("place", SpatialFieldKind.GeoShape);
        Append(tooShort, raw, 0);
        Append(tooShort, raw, 3);
        Assert.Throws<InvalidDataException>(() => tooShort.RemapDocumentIds([0, 1, 2]));

        using var doubled = new ShapeDocValuesFieldBuffer("place", SpatialFieldKind.GeoShape);
        Append(doubled, raw, 0);
        Append(doubled, raw, 3);
        Assert.Throws<InvalidDataException>(() => doubled.RemapDocumentIds([1, 0, 2, 1]));
    }

    [Fact(DisplayName = "Shape buffer: Its memory goes back to the pool once")]
    public void Dispose_ReturnsItsMemory()
    {
        var pool = new CountingPool();
        var buffer = new ShapeDocValuesFieldBuffer("place", SpatialFieldKind.GeoShape, pool);
        for (int document = 0; document < 5000; document++)
            buffer.AppendValue(document, 0, Primitives(document));
        Assert.True(pool.Rented > 0);

        buffer.Dispose();
        buffer.Dispose();

        Assert.Equal(pool.Rented, pool.Returned);
        Assert.Empty(buffer.Records);
    }

    private static void Append(ShapeDocValuesFieldBuffer buffer, bool raw, int document)
    {
        if (raw)
            buffer.AppendRawRecord(document, 1, 1, Raw(document));
        else
            buffer.AppendValue(document, 0, Primitives(document));
    }

    private static byte[] Primitives(params int[] values)
        => [.. values.SelectMany(static value => Enumerable.Range(0, Size).Select(i => (byte)(value * 7 + i + (value >> 5))))];

    private static byte[] Raw(int value) => [.. Enumerable.Range(0, 72 + value % 5).Select(i => (byte)(value * 3 + i + (value >> 6)))];

    private sealed class CountingPool : ArrayPool<byte>
    {
        internal int Rented { get; private set; }
        internal int Returned { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            Rented++;
            return new byte[minimumLength];
        }

        public override void Return(byte[] array, bool clearArray = false) => Returned++;
    }
}
