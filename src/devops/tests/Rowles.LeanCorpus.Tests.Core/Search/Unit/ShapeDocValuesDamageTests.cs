using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.ShapeDocValues;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Search.Spatial.Internal;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Changes a small shape values file in every position. A changed file must be refused by the deep check, or still
/// hold records whose bounds, dimension and centroid are those of the shapes in them. It must never fail in another way.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class ShapeDocValuesDamageTests
{
    private const string Field = "shape";
    private const int MaxDoc = 9;

    [Theory(DisplayName = "Shape DocValues: A changed file is refused or still describes its shapes")]
    [InlineData(SpatialFieldKind.XYShape)]
    [InlineData(SpatialFieldKind.GeoShape)]
    public void ChangedFile_IsRefusedOrConsistent(SpatialFieldKind kind)
    {
        using var file = new ShapeFile(kind);
        file.Use(file.Body, reader =>
        {
            reader.DeepValidate();
            RequireConsistent(reader);
            foreach (var (document, primitives) in file.Documents)
                Assert.Equal(primitives.Select(Convert.ToHexString).Order(StringComparer.Ordinal), ReadPrimitives(reader, Field, document).Select(Convert.ToHexString).Order(StringComparer.Ordinal));
        });

        int refused = 0;
        for (int offset = 0; offset < file.Body.Length; offset++)
        {
            byte original = file.Body[offset];
            var values = Enumerable.Range(0, 8).Select(bit => (byte)(original ^ 1 << bit)).Append((byte)(original + 1)).Append((byte)(original - 1)).Distinct();
            foreach (byte value in values)
            {
                byte[] changed = (byte[])file.Body.Clone();
                changed[offset] = value;
                string change = $"Byte {offset} changed from {original} to {value}";
                try
                {
                    file.Use(changed, reader =>
                    {
                        var refusal = Record.Exception(() => reader.DeepValidate());
                        Assert.True(refusal is null or InvalidDataException, $"{change}: {refusal}");
                        if (refusal is not null)
                            refused++;

                        var failure = Record.Exception(() => RequireConsistent(reader));
                        Assert.True(failure is null || refusal is not null && failure is InvalidDataException or Xunit.Sdk.XunitException, $"{change}, accepted {refusal is null}: {failure}");
                    });
                }
                catch (InvalidDataException)
                {
                    refused++;
                }
                catch (Exception exception) when (exception is not Xunit.Sdk.XunitException)
                {
                    Assert.Fail($"{change}: {exception}");
                }
            }
        }

        Assert.True(refused > file.Body.Length * 5, $"Only {refused} changes to {file.Body.Length} bytes were refused.");
    }

    private static void RequireConsistent(ShapeDocValuesReader reader)
    {
        foreach (string field in reader.FieldNames)
        {
            var metadata = reader.GetFieldMetadata(field);
            int found = 0;
            for (int document = -1; document <= MaxDoc; document++)
            {
                if (!reader.TryGetRecordMetadata(field, document, out var record))
                {
                    Assert.Equal(0, reader.VisitPrimitives(field, document, static _ => Assert.Fail("A missing record has no shapes.")));
                    continue;
                }

                found++;
                var visited = new List<ShapePrimitive>();
                Assert.Equal((int)record.PrimitiveCount, reader.VisitPrimitives(field, document, visited.Add));
                var again = new List<ShapePrimitive>();
                Assert.Equal(visited.Count, reader.VisitPrimitives(field, record, again.Add));
                Assert.Equal(visited, again);
                reader.ValidateRecordSemantics(field, document);
                Assert.Equal((int)record.ValueCount, visited.Select(static primitive => primitive.ValueOrdinal).Distinct().Count());

                var vertices = visited.SelectMany(static primitive => new[] { primitive.A, primitive.B, primitive.C }).ToArray();
                Assert.Equal((SpatialDimension)visited.Max(static primitive => primitive.Kind switch { ShapePrimitiveKind.Point => (int)SpatialDimension.Point, ShapePrimitiveKind.Line => (int)SpatialDimension.Line, _ => (int)SpatialDimension.Area }), record.HighestDimension);
                (uint lowX, uint highX, uint lowY, uint highY) = metadata.Kind == SpatialFieldKind.XYShape
                    ? (record.Bound0, record.Bound1, record.Bound2, record.Bound3)
                    : (record.Bound4, record.Bound5, record.Bound0, record.Bound1);
                Assert.Equal(vertices.Min(static vertex => vertex.X), ShapePrimitiveCodec.DecodeXKey(lowX, metadata.Kind));
                Assert.Equal(vertices.Max(static vertex => vertex.X), ShapePrimitiveCodec.DecodeXKey(highX, metadata.Kind));
                Assert.Equal(vertices.Min(static vertex => vertex.Y), ShapePrimitiveCodec.DecodeYKey(lowY, metadata.Kind));
                Assert.Equal(vertices.Max(static vertex => vertex.Y), ShapePrimitiveCodec.DecodeYKey(highY, metadata.Kind));
            }

            Assert.Equal(metadata.RecordCount, found);
        }
    }

    [Fact(DisplayName = "Shape DocValues: A record that does not describe its shapes is refused")]
    public void WrongSummary_IsRefused()
    {
        using var file = new ShapeFile(SpatialFieldKind.XYShape);
        int record = file.Record(0);
        const string shape = "bounds or dimension do not match", centroid = "centroid does not match";
        file.Refuse(shape, body => body[record + 8]--);
        // A lower minimum and a higher maximum are both still possible bounds.
        file.Refuse(shape, body => body[record + 12 + 3]--);
        file.Refuse(shape, body => body[record + 16 + 3]++);
        file.Refuse(shape, body => body[record + 20 + 3]--);
        file.Refuse(shape, body => body[record + 24 + 3]++);
        file.Refuse(centroid, body => Scale(body, record + 36));
        file.Refuse(centroid, body => Scale(body, record + 44));
        file.Refuse(centroid, body => Scale(body, record + 60));
        file.Refuse("counts values that it does not hold", body => body[record]++);

        using var geo = new ShapeFile(SpatialFieldKind.GeoShape);
        geo.Refuse(centroid, body => Scale(body, geo.Record(0) + 52));

        static void Scale(byte[] body, int offset)
        {
            double value = BinaryPrimitives.ReadDoubleLittleEndian(body.AsSpan(offset));
            Assert.NotEqual(0, value);
            BinaryPrimitives.WriteDoubleLittleEndian(body.AsSpan(offset), value * 1.000001);
        }
    }

    [Fact(DisplayName = "Shape DocValues: Bounds that releases before 4.3 rounded differently are accepted")]
    public void BoundsFromBefore43_AreAccepted()
    {
        const SpatialFieldKind kind = SpatialFieldKind.GeoShape;
        byte[] point = new byte[ShapePrimitiveCodec.PackedValueLength];
        ShapePrimitiveCodec.EncodePoint(point, kind, new(0, -89.96), 0);
        using var file = new ShapeFile(kind, [(1, [point])]);
        byte[] older = ShapeDocValuesMetadata.Compute(kind, 1, point, encodeAsBefore43: true).Bounds;
        Assert.NotEqual(ShapeDocValuesMetadata.Compute(kind, 1, point).Bounds, older);

        byte[] body = (byte[])file.Body.Clone();
        older.CopyTo(body, file.Record(0) + 12);

        file.Use(body, static reader => reader.DeepValidate());
        file.Refuse("bounds or dimension do not match", changed => changed[file.Record(0) + 12 + 3] -= 2);
    }

    [Fact(DisplayName = "Shape DocValues: Reading one document refuses its damaged shapes")]
    public void DamagedShapes_AreRefusedWithoutADeepCheck()
    {
        using var file = new ShapeFile(SpatialFieldKind.XYShape);
        int tree = file.Record(0) + 72;
        Assert.Equal((1, 3), (file.Body[tree + 4], file.Body[tree + 24]));

        RefuseRead(file, "canonical byte order", body =>
        {
            byte[] first = body.AsSpan(tree + 28, 28).ToArray();
            body.AsSpan(tree + 56, 28).CopyTo(body.AsSpan(tree + 28));
            first.CopyTo(body, tree + 56);
        });
        RefuseRead(file, "outside its record", body => body[file.Record(0)] = 2);
        // The lowest first pair and the highest second pair, each made one step looser.
        RefuseRead(file, "leaf bounds do not match", body => body[tree + 8 + 3]--);
        RefuseRead(file, "leaf bounds do not match", body => body[tree + 12 + 3]--);
        RefuseRead(file, "leaf bounds do not match", body => body[tree + 16 + 3]++);
        RefuseRead(file, "leaf bounds do not match", body => body[tree + 20 + 3]++);

        using var geo = new ShapeFile(SpatialFieldKind.GeoShape);
        RefuseRead(geo, "inconsistent wrap flag", body => body[geo.Record(0) + 9] ^= 1);

        static void RefuseRead(ShapeFile file, string reason, Action<byte[]> change)
        {
            byte[] changed = (byte[])file.Body.Clone();
            change(changed);
            file.Use(changed, reader =>
            {
                int document = file.Documents[0].Document;
                Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => reader.VisitPrimitives(Field, document, static _ => { })).Message, StringComparison.Ordinal);
                Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => reader.ValidateRecordSemantics(Field, document)).Message, StringComparison.Ordinal);
                Assert.True(reader.VisitPrimitives(Field, file.Documents[1].Document, static _ => { }) > 0);
            });
        }
    }

    [Fact(DisplayName = "Shape DocValues: Rounding in the centroid of many shapes in any order is accepted")]
    public void CentroidRounding_IsAccepted()
    {
        var random = new Random(5); // NOSONAR: S2245, a seeded generator makes a failure repeatable; nothing here is security-sensitive.
        foreach (var kind in new[] { SpatialFieldKind.XYShape, SpatialFieldKind.GeoShape })
        {
            foreach (double scale in new[] { 1e-6, 1, 80 })
            {
                // Coordinates on both sides of zero, so that the sums nearly cancel out.
                var shapes = Enumerable.Range(0, 5000).Select(_ =>
                {
                    byte[] bytes = new byte[ShapePrimitiveCodec.PackedValueLength];
                    double x = (random.NextDouble() - 0.5) * scale, y = (random.NextDouble() - 0.5) * scale;
                    ShapePrimitiveCodec.EncodePoint(bytes, kind, new ShapeVertex(x, y), 0);
                    return bytes;
                }).ToArray();
                using var file = new ShapeFile(kind, [(0, shapes)]);
                file.Use(file.Body, static reader => reader.DeepValidate());
            }
        }
    }

    private static List<byte[]> ReadPrimitives(ShapeDocValuesReader reader, string field, int document)
    {
        // Each leaf holds up to sixteen shapes after a 28-byte header, below a 72-byte record header.
        byte[] record = reader.ReadRecordBytes(field, document);
        var found = new List<byte[]>();
        Visit(72);
        return found;

        void Visit(int node)
        {
            if (record[node + 4] == 1)
            {
                int count = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(node + 24));
                for (int i = 0; i < count; i++)
                    found.Add(record.AsSpan(node + 28 + i * 28, 28).ToArray());
                return;
            }

            Visit(node + 28);
            Visit(node + 28 + BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(node + 24)));
        }
    }

    private sealed class ShapeFile : IDisposable
    {
        private readonly string _path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"lc_shape_damage_{Guid.NewGuid():N}.dvg");

        internal ShapeFile(SpatialFieldKind kind, IReadOnlyList<(int Document, byte[][] Primitives)>? documents = null)
        {
            Documents = documents ?? CreateDocuments(kind);
            using var buffer = new ShapeDocValuesFieldBuffer(Field, kind);
            foreach (var (document, primitives) in Documents)
            {
                foreach (var value in primitives.GroupBy(static bytes => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(24)) >> 6).OrderBy(static value => value.Key))
                    buffer.AppendValue(document, value.Key, value.SelectMany(static bytes => bytes).ToArray());
            }

            ShapeDocValuesWriter.Write(_path, MaxDoc, new Dictionary<string, ShapeDocValuesFieldBuffer> { [Field] = buffer });
            using var input = new IndexInput(_path);
            using var session = CodecFileReader.Open(input, ShapeDocValuesCodecFiles.Data);
            Body = session.ReadBody();
        }

        internal IReadOnlyList<(int Document, byte[][] Primitives)> Documents { get; }

        internal byte[] Body { get; }

        /// <summary>Where a record starts, from the directory of sixteen-byte entries before the sixteen-byte field footer.</summary>
        internal int Record(int index)
        {
            int section = (int)BinaryPrimitives.ReadInt64LittleEndian(Body.AsSpan(Body.Length - 8));
            int directory = (int)BinaryPrimitives.ReadInt64LittleEndian(Body.AsSpan(section - 8));
            return (int)BinaryPrimitives.ReadInt64LittleEndian(Body.AsSpan(directory + index * 16 + 4));
        }

        internal void Use(byte[] body, Action<ShapeDocValuesReader> read)
        {
            CodecFileWriter.WriteAtomically(_path, ShapeDocValuesCodecFiles.Data, durable: false, output => output.WriteBytes(body));
            using var reader = ShapeDocValuesReader.Open(_path);
            read(reader);
        }

        internal void Refuse(string reason, Action<byte[]> change)
        {
            byte[] changed = (byte[])Body.Clone();
            change(changed);
            var exception = Assert.Throws<InvalidDataException>(() => Use(changed, static reader => reader.DeepValidate()));
            Assert.Contains(reason, exception.Message, StringComparison.Ordinal);
        }

        public void Dispose() => File.Delete(_path);

        private static List<(int, byte[][])> CreateDocuments(SpatialFieldKind kind)
        {
            // A triangle, a line and a point as three values; one line; and enough points for a tree of leaves.
            return
            [
                (1, [Shape(bytes => ShapePrimitiveCodec.EncodeTriangle(bytes, kind, new(1, 2), true, new(9, 3), true, new(4, 8), true, 0)),
                     Shape(bytes => ShapePrimitiveCodec.EncodeLine(bytes, kind, new(-3, 2), new(5, 6), 1)),
                     Shape(bytes => ShapePrimitiveCodec.EncodePoint(bytes, kind, new(2, 20), 2))]),
                (4, [Shape(bytes => ShapePrimitiveCodec.EncodeLine(bytes, kind, new(170, 1), new(175, 7), 0))]),
                (7, [.. Enumerable.Range(0, 20).Select(i => Shape(bytes => ShapePrimitiveCodec.EncodePoint(bytes, kind, new(i % 5 - 7, i), 0)))]),
            ];

            static byte[] Shape(Action<byte[]> encode)
            {
                byte[] bytes = new byte[ShapePrimitiveCodec.PackedValueLength];
                encode(bytes);
                return bytes;
            }
        }
    }
}
