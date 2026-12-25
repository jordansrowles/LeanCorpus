using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs.PackedBkd.Internal;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Changes a small spatial tree in every position. A changed tree must be refused, or still answer every search as a
/// plain scan of its points would. It must never fail in another way.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class PackedBkdDamageTests
{
    private const string Field = "location";

    public enum Tree { Close, Spread, SinglePointLeaves, SevenDimensions, EqualPoints, ThreeLeaves }

    [Theory(DisplayName = "Packed BKD: A changed tree is refused or still answers as a plain scan would")]
    [InlineData(Tree.Close)]
    [InlineData(Tree.Spread)]
    [InlineData(Tree.SinglePointLeaves)]
    [InlineData(Tree.SevenDimensions)]
    [InlineData(Tree.EqualPoints)]
    public void ChangedTree_IsRefusedOrConsistent(Tree tree)
    {
        using var file = new TreeFile(tree);
        file.Use(file.Body, reader =>
        {
            reader.DeepValidate();
            RequireConsistent(reader, file.Points);
        });

        int refused = 0;
        for (int offset = 0; offset < file.Body.Length; offset++)
        {
            byte original = file.Body[offset];
            var values = Enumerable.Range(0, 8).Select(bit => (byte)(original ^ 1 << bit))
                .Append((byte)(original + 1)).Append((byte)(original - 1)).Distinct();
            foreach (byte value in values)
            {
                byte[] changed = (byte[])file.Body.Clone();
                changed[offset] = value;
                try
                {
                    file.Use(changed, reader =>
                    {
                        if (Refuses(() => reader.DeepValidate()))
                        {
                            refused++;
                            // Searches do not check everything, but must still end, and fail only as damage.
                            foreach (string name in reader.FieldNames)
                                Refuses(() => Search(reader, name));
                            return;
                        }

                        // The deep check accepted it, so nothing may refuse it now.
                        var failure = Record.Exception(() => RequireConsistent(reader));
                        Assert.True(failure is null, $"Byte {offset} changed from {original} to {value} passed the deep check: {failure}");
                    });
                }
                catch (InvalidDataException)
                {
                    refused++;
                }
                catch (Exception exception) when (exception is not Xunit.Sdk.XunitException)
                {
                    Assert.Fail($"Byte {offset} changed from {original} to {value}: {exception}");
                }
            }
        }

        Assert.True(refused > file.Body.Length, $"Only {refused} changes to {file.Body.Length} bytes were refused.");
    }

    #region Exact damage

    [Fact(DisplayName = "Packed BKD: Each kind of damaged leaf is refused for its own reason")]
    public void DamagedLeaf_IsRefusedForItsReason()
    {
        using var file = new TreeFile(Tree.Spread);
        var layout = new Layout(file.Body);
        int leaf = layout.Leaf(0);
        int count = file.Body[leaf];
        int width = file.Body[leaf + 2];
        Assert.True(count > 2 && width == 1 && file.Body[leaf + 3] == PackedBkdFormat.RawValues);
        int documents = leaf + 8 + 16;
        int values = documents + count * width;

        file.RefuseEverywhere("invalid leaf metadata", body => body[leaf] = 0);
        file.RefuseEverywhere("invalid leaf metadata", body => body[leaf] = (byte)(layout.MaxPointsPerLeaf + 1));
        file.RefuseEverywhere("invalid leaf metadata", body => body[leaf + 2] = 5);
        file.RefuseEverywhere("invalid leaf metadata", body => body[leaf + 3] = PackedBkdFormat.PrefixValues + 1);
        file.RefuseEverywhere("invalid leaf metadata", body => body[leaf + 7] = 0x80);
        file.Refuse("non-minimal document encoding", body =>
        {
            // The same documents, counted from one lower.
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(leaf + 4), BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(leaf + 4)) - 1);
            for (int i = 0; i < count; i++)
                body[documents + i]++;
        });
        file.RefuseEverywhere("overflowing document ID", body => BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(leaf + 4), int.MaxValue));
        file.Refuse("unordered leaf", body =>
        {
            byte[] first = body.AsSpan(values, 8).ToArray();
            body.AsSpan(values + 8, 8).CopyTo(body.AsSpan(values));
            first.CopyTo(body, values + 8);
        });
        file.Refuse("bounds inconsistent with its leaf values", body => body[leaf + 8 + 3]++);
        file.RefuseEverywhere("inverted leaf bounds in dimension 1", body =>
        {
            body.AsSpan(leaf + 8 + 4, 4).Fill(0xFF);
            body.AsSpan(leaf + 16 + 4, 4).Clear();
        });
    }

    [Fact(DisplayName = "Packed BKD: Damaged tree metadata is refused for its own reason")]
    public void DamagedTree_IsRefusedForItsReason()
    {
        using var file = new TreeFile(Tree.Spread);
        var layout = new Layout(file.Body);
        void AddToInt64(byte[] body, int offset, long change)
            => BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(offset), BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(offset)) + change);

        file.Refuse("tree metadata is inconsistent", body => AddToInt64(body, 16, 1));
        file.Refuse("document count is inconsistent", body => body[24]--);
        file.RefuseEverywhere("invalid split dimension", body => body[layout.SplitDimensions] = 2);
        file.RefuseEverywhere("split outside its cell bounds", body => body.AsSpan(layout.SplitValues, 4).Fill(0xFF));
        file.RefuseEverywhere("split outside its cell bounds", body => body.AsSpan(layout.SplitValues, 4).Clear());
        // A split decides which cell each leaf must lie in.
        file.RefuseEverywhere("leaf bounds outside its cell", body => body[layout.SplitValues + 3]++);
        file.RefuseEverywhere("unsorted leaf offsets", body => body.AsSpan(layout.LeafOffsets + 16, 8).Clear());
        file.RefuseEverywhere("out-of-range leaf offset", body => body.AsSpan(layout.LeafOffsets + 8, 8).Clear());
        file.RefuseEverywhere("out-of-range leaf offset", body => body[layout.LeafOffsets + 8 + 7] = 0x80);
        file.RefuseEverywhere("out-of-range leaf offset", body => body[layout.LeafOffsets + 8 + 4] = 1);
        file.Refuse("refers to a document outside the segment", static _ => { }, documentCount: file.Points.Max(static point => point.Document));
        file.Use(file.Body, reader => reader.DeepValidate(file.Points.Max(static point => point.Document) + 1));
    }

    [Fact(DisplayName = "Packed BKD: Equal points out of document order, or left over in a leaf, are refused")]
    public void EqualPoints_DamageIsRefused()
    {
        // One leaf: 8 bytes of header, 16 of bounds, 2 prefix lengths, the 8 shared bytes, then a byte for each document.
        using var file = new TreeFile(Tree.EqualPoints);
        int leaf = new Layout(file.Body).Leaf(0);
        int documents = leaf + 34;
        Assert.Equal(new byte[] { 0, 1, 2 }, file.Body[documents..(documents + 3)]);

        file.Refuse("unordered leaf", body => (body[documents], body[documents + 1]) = (1, 0));
        file.RefuseEverywhere("invalid leaf payload length", body => body[leaf] = 2, searchReason: "did not consume its payload");
        file.RefuseEverywhere("invalid value prefix", body => body[leaf + 24] = 5);
    }

    [Fact(DisplayName = "Packed BKD: Documents stored in more bytes than needed are refused")]
    public void WiderDocumentsThanNeeded_AreRefused()
    {
        using var file = new TreeFile(Tree.Close);
        int leaf = new Layout(file.Body).Leaf(0);
        int count = file.Body[leaf], width = file.Body[leaf + 2];
        Assert.True(width > 1 && file.Body[leaf + 3] == PackedBkdFormat.PrefixValues);
        int documents = leaf + 26 + file.Body[leaf + 24] + file.Body[leaf + 25];

        file.Refuse("non-minimal document encoding", body =>
        {
            for (int i = 0; i < count; i++)
                body.AsSpan(documents + i * width + 1, width - 1).Clear();
        });
    }

    [Fact(DisplayName = "Packed BKD: Bytes between fields are refused")]
    public void GapBetweenFields_IsRefused()
    {
        using var file = new TreeFile(Tree.Spread, secondField: true);
        int footer = file.Body.Length - 16;
        int directory = checked((int)BinaryPrimitives.ReadInt64LittleEndian(file.Body.AsSpan(footer + 8)));
        byte[] widened = new byte[file.Body.Length + 1];
        file.Body.AsSpan(0, directory).CopyTo(widened);
        file.Body.AsSpan(directory).CopyTo(widened.AsSpan(directory + 1));
        BinaryPrimitives.WriteInt64LittleEndian(widened.AsSpan(footer + 1 + 8), directory + 1);

        var exception = Assert.Throws<InvalidDataException>(() => file.Use(widened, static reader => reader.DeepValidate()));
        Assert.Contains("trailing or unparsed bytes", exception.Message, StringComparison.Ordinal);
        file.Use(file.Body, static reader => reader.DeepValidate());
    }

    #endregion

    #region Traversal

    [Fact(DisplayName = "Packed BKD: Traversal counts exactly the cells, leaves and points it reads")]
    public void Traversal_ReportsExactWork()
    {
        // Eight points on a line, one to a leaf: fifteen cells, three levels below the root.
        using var file = new TreeFile(Tree.SinglePointLeaves);
        file.Use(file.Body, static reader =>
        {
            var everything = new BoxVisitor(Bytes(0, 0), Bytes(7, 0));
            Assert.True(reader.Intersect(Field, ref everything, out var stats));
            Assert.Equal((15, 0, 8, 8, 0, 8), (stats.CellsVisited, stats.CellsPruned, stats.LeavesVisited, stats.LeavesSemanticallyValidated, stats.PackedValuesDecoded, stats.DocumentsVisited));
            Assert.Equal(Enumerable.Range(0, 8), everything.Documents);

            // Every point is read when no cell is known to be inside.
            var crossing = new BoxVisitor(Bytes(0, 0), Bytes(7, 0), alwaysCrosses: true);
            Assert.True(reader.Intersect(Field, ref crossing, out stats));
            Assert.Equal((15, 8, 8), (stats.CellsVisited, stats.PackedValuesDecoded, stats.DocumentsVisited));

            // The nearest single point to the left edge: its path of four cells, with every other cell pruned.
            var nearest = new NearestVisitor(0, 0, 1);
            Assert.True(reader.TraverseBestFirst(Field, ref nearest, out stats));
            Assert.Equal([0], nearest.Documents);
            Assert.Equal((4, 3, 1, 1, 1, 1), (stats.CellsVisited, stats.CellsPruned, stats.LeavesVisited, stats.LeavesSemanticallyValidated, stats.PackedValuesDecoded, stats.DocumentsVisited));
            Assert.Equal(4, stats.PeakFrontierSize);
        });
    }

    [Fact(DisplayName = "Packed BKD: A nearest search accounts for every cell once")]
    public void NearestSearch_AccountsForEveryCell()
    {
        using var file = new TreeFile(Tree.SinglePointLeaves);
        file.Use(file.Body, static reader =>
        {
            long skippedLeaves = 0;
            for (uint target = 0; target < 8; target++)
            {
                for (int wanted = 1; wanted <= 8; wanted++)
                {
                    var nearest = new NearestVisitor(target, 0, wanted);
                    Assert.True(reader.TraverseBestFirst(Field, ref nearest, out var stats));
                    // Each cell that is split adds two. A leaf opened and then skipped is counted as both visited and pruned.
                    long skipped = stats.LeavesVisited - stats.DocumentsVisited;
                    Assert.Equal(1 + 2 * (stats.CellsVisited - stats.LeavesVisited) + skipped, stats.CellsVisited + stats.CellsPruned);
                    Assert.Equal(stats.LeavesVisited, stats.LeavesSemanticallyValidated);
                    skippedLeaves += skipped;
                }
            }

            Assert.True(skippedLeaves > 0, "No leaf was skipped by its own bounds.");
        });
    }

    [Theory(DisplayName = "Packed BKD: A tree as deep as allowed is read and a deeper one is refused")]
    [InlineData(Tree.SinglePointLeaves, 8, 3)]
    [InlineData(Tree.ThreeLeaves, 3, 2)]
    public void TreeDepth_LimitIsExact(Tree tree, int leaves, int depth)
    {
        using var file = new TreeFile(tree);
        file.UseCursor(depth, cursor =>
        {
            var stats = default(PackedBkdTraversalStats);
            cursor.DeepValidate(int.MaxValue);
            var box = new BoxVisitor(Bytes(0, 0), Bytes(7, 0));
            cursor.Intersect(ref box, ref stats);
            Assert.Equal(leaves, box.Documents.Count);
            var nearest = new NearestVisitor(0, 0, 8);
            cursor.TraverseBestFirst(ref nearest, ref stats);
            Assert.Equal(leaves, nearest.Documents.Count());
        });
        file.UseCursor(depth - 1, static cursor =>
        {
            var stats = default(PackedBkdTraversalStats);
            var box = new BoxVisitor(Bytes(0, 0), Bytes(7, 0));
            var nearest = new NearestVisitor(0, 0, 8);
            Assert.All(new Action[]
            {
                () => cursor.DeepValidate(int.MaxValue),
                () => cursor.Intersect(ref box, ref stats),
                () => cursor.TraverseBestFirst(ref nearest, ref stats),
            }, static read => Assert.Contains("maximum tree depth", Assert.Throws<InvalidDataException>(read).Message, StringComparison.Ordinal));
        });
    }

    [Fact(DisplayName = "Packed BKD: A closed cursor refuses to read and can be closed again")]
    public void ClosedCursor_RefusesToRead()
    {
        using var file = new TreeFile(Tree.Close);
        file.UseCursor(maximumDepth: 64, static cursor =>
        {
            cursor.DeepValidate(int.MaxValue);
            cursor.Dispose();
            cursor.Dispose();
            var stats = default(PackedBkdTraversalStats);
            var box = new BoxVisitor(Bytes(0, 0), Bytes(7, 0));
            var nearest = new NearestVisitor(0, 0, 1);
            Assert.Throws<ObjectDisposedException>(() => cursor.DeepValidate(int.MaxValue));
            Assert.Throws<ObjectDisposedException>(() => cursor.Intersect(ref box, ref stats));
            Assert.Throws<ObjectDisposedException>(() => cursor.TraverseBestFirst(ref nearest, ref stats));
        });
    }

    [Fact(DisplayName = "Packed BKD: A nearest search refuses a field without two dimensions, and an impossible distance")]
    public void NearestSearch_RefusesWhatItCannotRank()
    {
        using var shapes = new TreeFile(Tree.SevenDimensions);
        shapes.Use(shapes.Body, static reader =>
        {
            var nearest = new NearestVisitor(0, 0, 1);
            Assert.Contains("compatible 2D field",
                Assert.Throws<InvalidDataException>(() => reader.TraverseBestFirst(Field, ref nearest, out _)).Message, StringComparison.Ordinal);
        });

        using var points = new TreeFile(Tree.Close);
        points.Use(points.Body, static reader => Assert.All([double.NaN, double.PositiveInfinity, -1.0], distance =>
        {
            var nearest = new NearestVisitor(0, 0, 1, distance);
            Assert.Contains("invalid cell lower bound",
                Assert.Throws<InvalidDataException>(() => reader.TraverseBestFirst(Field, ref nearest, out _)).Message, StringComparison.Ordinal);
        }));
    }

    #endregion

    #region Helpers

    private static byte[] Bytes(params uint[] values)
    {
        byte[] bytes = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), values[i]);
        return bytes;
    }

    private static bool Refuses(Action read)
    {
        try
        {
            read();
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    private static void Search(PackedBkdReader reader, string field)
    {
        int length = reader.GetFieldMetadata(field).Config.IndexedBytesLength;
        byte[] highest = new byte[length];
        highest.AsSpan().Fill(0xFF);
        var inside = new BoxVisitor(new byte[length], highest);
        reader.Intersect(field, ref inside);
        var crossing = new BoxVisitor(new byte[length], highest, alwaysCrosses: true);
        reader.Intersect(field, ref crossing);
        if (length == 8)
        {
            var nearest = new NearestVisitor(5, 5, 3);
            reader.TraverseBestFirst(field, ref nearest, out _);
        }
    }

    private static void RequireConsistent(PackedBkdReader reader, IReadOnlyList<Point>? expected = null)
    {
        foreach (string field in reader.FieldNames)
        {
            var metadata = reader.GetFieldMetadata(field);
            int length = metadata.Config.IndexedBytesLength;
            byte[] highest = new byte[length];
            highest.AsSpan().Fill(0xFF);
            var all = new BoxVisitor(new byte[length], highest, alwaysCrosses: true);
            Assert.True(reader.Intersect(field, ref all));
            var points = all.Points;
            Assert.Equal((metadata.PointCount, metadata.DocumentCount), (points.Count, points.Select(static point => point.Document).Distinct().Count()));
            if (expected is not null)
                Assert.Equal(expected.Select(Describe).Order(StringComparer.Ordinal), points.Select(Describe).Order(StringComparer.Ordinal));

            // Boxes whose corners are taken from the points, so that every cell boundary is met.
            for (int first = 0; first < points.Count; first++)
            {
                byte[] minimum = new byte[length], maximum = new byte[length];
                byte[] one = points[first].Value, other = points[(first * 7 + 3) % points.Count].Value;
                for (int dimension = 0; dimension < length; dimension += 4)
                {
                    bool ordered = one.AsSpan(dimension, 4).SequenceCompareTo(other.AsSpan(dimension, 4)) <= 0;
                    (ordered ? one : other).AsSpan(dimension, 4).CopyTo(minimum.AsSpan(dimension));
                    (ordered ? other : one).AsSpan(dimension, 4).CopyTo(maximum.AsSpan(dimension));
                }

                var box = new BoxVisitor(minimum, maximum);
                reader.Intersect(field, ref box);
                Assert.Equal(points.Where(point => BoxVisitor.Contains(minimum, maximum, point.Value)).Select(static point => point.Document).Order(), box.Documents.Order());
            }

            if (metadata.Config.Dimensions != 2)
                continue;
            for (int target = 0; target < points.Count; target += 3)
            {
                uint x = BinaryPrimitives.ReadUInt32BigEndian(points[target].Value), y = BinaryPrimitives.ReadUInt32BigEndian(points[target].Value.AsSpan(4)) ^ 1;
                var nearest = new NearestVisitor(x, y, 3);
                reader.TraverseBestFirst(field, ref nearest, out _);
                Assert.Equal(points.Select(point => NearestVisitor.Distance(x, y, point.Value)).Order().Take(3), nearest.Distances);
            }
        }

        static string Describe(Point point) => $"{Convert.ToHexString(point.Value)} {point.Document}";
    }

    private sealed record Point(int Document, byte[] Value);

    /// <summary>Where the parts of the first field start. The field header is 32 bytes.</summary>
    private sealed class Layout(byte[] body)
    {
        private readonly int _indexedBytes = body[5] * 4;
        private readonly int _leaves = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(12));

        internal int MaxPointsPerLeaf => BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(8));
        internal int SplitDimensions => 32 + _indexedBytes * 2;
        internal int SplitValues => SplitDimensions + _leaves - 1;
        internal int LeafOffsets => SplitValues + (_leaves - 1) * 4;
        internal int Leaf(int index) => LeafOffsets + (_leaves + 1) * 8 + (int)BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(LeafOffsets + index * 8));
    }

    private sealed class TreeFile : IDisposable
    {
        private readonly string _directory = PackedBkdTestSupport.CreateDirectory();
        private readonly string _path;

        internal TreeFile(Tree tree, bool secondField = false)
        {
            _path = Path.Combine(_directory, "tree.pbkd");
            Points = CreatePoints(tree);
            var config = tree switch
            {
                Tree.Close => PackedBkdConfig.Point2D(maxPointsPerLeaf: 4),
                Tree.Spread => PackedBkdConfig.Point2D(maxPointsPerLeaf: 3),
                Tree.SinglePointLeaves or Tree.ThreeLeaves => PackedBkdConfig.Point2D(maxPointsPerLeaf: 1),
                Tree.EqualPoints => PackedBkdConfig.Point2D(maxPointsPerLeaf: 3),
                _ => PackedBkdConfig.Shape7D4Indexed(maxPointsPerLeaf: 3),
            };
            using var first = Fill();
            using var second = Fill();
            var fields = new Dictionary<string, PackedBkdFieldBuffer> { [Field] = first };
            if (secondField)
                fields["other"] = second;
            PackedBkdWriter.Write(_path, fields);
            Body = PackedBkdTestSupport.ReadBody(_path);

            PackedBkdFieldBuffer Fill()
            {
                var buffer = new PackedBkdFieldBuffer(config);
                foreach (var point in Points)
                    buffer.Append(point.Value, point.Document);
                return buffer;
            }
        }

        internal IReadOnlyList<Point> Points { get; }

        internal byte[] Body { get; }

        internal void Use(byte[] body, Action<PackedBkdReader> read)
        {
            PackedBkdTestSupport.RewriteBody(_path, body);
            using var reader = PackedBkdReader.Open(_path);
            read(reader);
        }

        internal void UseCursor(int maximumDepth, Action<PackedBkdFieldCursor> read)
        {
            PackedBkdFieldMetadata metadata = default;
            Use(Body, reader => metadata = reader.GetFieldMetadata(Field));
            using var input = new IndexInput(_path);
            using var session = CodecFileReader.Open(input, PackedBkdCodecFiles.Descriptor, ownsInput: true);
            using var body = session.OpenBodyInput();
            using var cursor = new PackedBkdFieldCursor(body, Field, metadata, maximumDepth);
            read(cursor);
        }

        internal void Refuse(string reason, Action<byte[]> change, int documentCount = int.MaxValue)
        {
            byte[] changed = (byte[])Body.Clone();
            change(changed);
            var exception = Assert.Throws<InvalidDataException>(() => Use(changed, reader => reader.DeepValidate(documentCount)));
            Assert.Contains(reason, exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Requires a deep check and every kind of search to refuse a change, each for the given reason.</summary>
        internal void RefuseEverywhere(string reason, Action<byte[]> change, string? searchReason = null)
        {
            Refuse(reason, change);
            byte[] changed = (byte[])Body.Clone();
            change(changed);
            byte[] lowest = new byte[8], highest = Bytes(uint.MaxValue, uint.MaxValue);
            Use(changed, reader => Assert.All(new Action[]
            {
                () => { var inside = new BoxVisitor(lowest, highest); reader.Intersect(Field, ref inside); },
                () => { var crossing = new BoxVisitor(lowest, highest, alwaysCrosses: true); reader.Intersect(Field, ref crossing); },
                () => { var nearest = new NearestVisitor(0, 0, 100); reader.TraverseBestFirst(Field, ref nearest, out _); },
            }, search => Assert.Contains(searchReason ?? reason, Assert.Throws<InvalidDataException>(search).Message, StringComparison.Ordinal)));
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);

        private static List<Point> CreatePoints(Tree tree)
        {
            var random = new Random(20); // NOSONAR: S2245, a seeded generator makes a failure repeatable; nothing here is security-sensitive.
            return tree switch
            {
                // Few distinct values, so leaves share prefixes and hold equal points; documents far apart and repeated.
                Tree.Close => [.. Enumerable.Range(0, 23).Select(i => new Point(i % 9 * (i % 2 == 0 ? 1 : 9000), Bytes((uint)random.Next(12), (uint)random.Next(6))))],
                Tree.Spread => [.. Enumerable.Range(0, 14).Select(i => new Point(i, Bytes((uint)random.NextInt64(1, uint.MaxValue), (uint)random.NextInt64(1, uint.MaxValue))))],
                Tree.EqualPoints => [.. Enumerable.Range(0, 3).Select(static i => new Point(i, Bytes(5, 5)))],
                Tree.ThreeLeaves => [.. Enumerable.Range(0, 3).Select(static i => new Point(i, Bytes((uint)i, 0)))],
                Tree.SinglePointLeaves => [.. Enumerable.Range(0, 8).Select(static i => new Point(i, Bytes((uint)i, 0)))],
                _ => [.. Enumerable.Range(0, 11).Select(i => new Point(i, Bytes([.. Enumerable.Range(0, 7).Select(_ => (uint)random.Next(300))])))],
            };
        }
    }

    private readonly struct BoxVisitor(byte[] minimum, byte[] maximum, bool alwaysCrosses = false) : IPackedBkdIntersectVisitor
    {
        internal List<int> Documents { get; } = [];

        internal List<Point> Points { get; } = [];

        public PackedBkdCellRelation Compare(ReadOnlySpan<byte> cellMinimum, ReadOnlySpan<byte> cellMaximum)
        {
            if (alwaysCrosses)
                return PackedBkdCellRelation.Crosses;
            for (int i = 0; i < minimum.Length; i += 4)
            {
                if (cellMaximum.Slice(i, 4).SequenceCompareTo(minimum.AsSpan(i, 4)) < 0 || cellMinimum.Slice(i, 4).SequenceCompareTo(maximum.AsSpan(i, 4)) > 0)
                    return PackedBkdCellRelation.Outside;
            }

            return Contains(minimum, maximum, cellMinimum) && Contains(minimum, maximum, cellMaximum)
                ? PackedBkdCellRelation.Inside
                : PackedBkdCellRelation.Crosses;
        }

        public void Visit(int docId) => Documents.Add(docId);

        public void Visit(int docId, ReadOnlySpan<byte> packedValue)
        {
            Points.Add(new Point(docId, packedValue.ToArray()));
            if (Contains(minimum, maximum, packedValue))
                Documents.Add(docId);
        }

        internal static bool Contains(byte[] minimum, byte[] maximum, ReadOnlySpan<byte> value)
        {
            for (int i = 0; i < minimum.Length; i += 4)
            {
                if (value.Slice(i, 4).SequenceCompareTo(minimum.AsSpan(i, 4)) < 0 || value.Slice(i, 4).SequenceCompareTo(maximum.AsSpan(i, 4)) > 0)
                    return false;
            }

            return true;
        }
    }

    /// <summary>Keeps the nearest points by the sum of the distances along each axis.</summary>
    private sealed class NearestVisitor(uint x, uint y, int wanted, double? reported = null) : IPackedBkdBestFirstVisitor
    {
        private readonly List<(double Distance, int Document)> _nearest = [];

        internal IEnumerable<int> Documents => _nearest.Select(static found => found.Document);
        internal IEnumerable<double> Distances => _nearest.Select(static found => found.Distance);

        public double WorstCandidateDistance => _nearest[^1].Distance;
        public bool HasFullCandidateSet => _nearest.Count == wanted;
        public bool ShouldStop => false;
        public int CurrentCandidateCount => _nearest.Count;
        public int PeakCandidateCount => _nearest.Count;
        public long ExactDistanceCalculations => 0;
        public long FilterCandidatesRejected => 0;
        public long CandidateUpdates => 0;

        public double GetLowerBoundDistance(uint minimumX, uint maximumX, uint minimumY, uint maximumY)
            => reported ?? Outside(x, minimumX, maximumX) + Outside(y, minimumY, maximumY);

        public void Visit(int documentId, ReadOnlySpan<byte> packedValue)
        {
            _nearest.Add((Distance(x, y, packedValue), documentId));
            _nearest.Sort();
            if (_nearest.Count > wanted)
                _nearest.RemoveAt(wanted);
        }

        internal static double Distance(uint x, uint y, ReadOnlySpan<byte> value)
            => Math.Abs((double)x - BinaryPrimitives.ReadUInt32BigEndian(value)) + Math.Abs((double)y - BinaryPrimitives.ReadUInt32BigEndian(value[4..]));

        private static double Outside(uint value, uint minimum, uint maximum)
            => value < minimum ? (double)minimum - value : value > maximum ? (double)value - maximum : 0;
    }

    #endregion
}
