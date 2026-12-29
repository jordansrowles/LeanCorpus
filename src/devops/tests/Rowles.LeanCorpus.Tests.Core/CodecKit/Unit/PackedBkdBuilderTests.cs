using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs.PackedBkd.Internal;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Compares whole trees with ones built by a plain reference builder: every split, every leaf, and the order of the
/// points inside each leaf. The tree must not depend on whether it was built in memory or through a spill file.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class PackedBkdBuilderTests
{
    private const string Field = "location";

    public enum Shape { Even, OneWide, Together, FewValues, Equal }

    [Theory(DisplayName = "Packed BKD: A tree has exactly the splits and leaves it should")]
    [InlineData(1, 1, 1)]
    [InlineData(2, 2, 1)]
    [InlineData(2, 2, 3)]
    [InlineData(3, 3, 1)]
    [InlineData(7, 4, 1)]
    [InlineData(7, 4, 3)]
    [InlineData(8, 8, 1)]
    [InlineData(16, 8, 2)]
    public void Tree_MatchesReferenceBuilder(int dimensions, int indexed, int leafSize)
    {
        var config = new PackedBkdConfig(dimensions, indexed, 4, leafSize);
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            string path = Path.Combine(directory, "tree.pbkd");
            foreach (var shape in Enum.GetValues<Shape>())
            {
                foreach (int count in new[] { 1, 2, 5, 33, 90, 257 })
                {
                    var points = CreatePoints(shape, count, dimensions);
                    var expected = new Reference(config, points);
                    // A folder that does not exist yet has to be created for the spill file.
                    string spill = Path.Combine(directory, $"{shape}-{count}");
                    Write(path, config, points, new PackedBkdBuildOptions(1L << 20));
                    byte[] inMemory = PackedBkdTestSupport.ReadBody(path);
                    Check(path, inMemory, config, expected, $"{shape}, {count} points in memory");

                    Write(path, config, points, new PackedBkdBuildOptions(1L << 20, spill, ForceSpill: true));
                    byte[] spilled = PackedBkdTestSupport.ReadBody(path);
                    Check(path, spilled, config, expected, $"{shape}, {count} points spilled");
                    Assert.Equal(inMemory, spilled);
                    Assert.Empty(Directory.EnumerateFileSystemEntries(spill));
                }
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD: The points used here reach every rule for choosing a split")]
    public void Points_ReachEverySplitRule()
    {
        var config = new PackedBkdConfig(7, 4, 4, 1);
        var trees = Enum.GetValues<Shape>().Select(shape => new Reference(config, CreatePoints(shape, 257, 7))).ToArray();
        Assert.Contains(trees, static tree => tree.NeglectedSplits > 0);
        Assert.Contains(trees, static tree => tree.TightenedSplits > 0);
    }

    [Fact(DisplayName = "Packed BKD: A build through a file reads it in blocks, and gives the same tree with any budget")]
    public void SpilledTree_IsTheSameWithAnyBudget()
    {
        const int Count = 20_000;
        var config = new PackedBkdConfig(2, 2, 4, 64);
        string directory = RepositoryTemporaryStorage.NewPath("chaos", "packed-bkd-");
        try
        {
            string path = Path.Combine(directory, "tree.pbkd");
            string spill = Path.Combine(directory, "spill");
            Directory.CreateDirectory(spill);
            // The documents come in descending order, so they have to be counted too.
            var points = CreatePoints(Shape.Even, Count, 2).Select(static (point, i) => point with { Document = Count - 1 - i }).ToList();
            Write(path, config, points, new PackedBkdBuildOptions(1L << 24));
            byte[] expected = PackedBkdTestSupport.ReadBody(path);

            var operations = new List<int>();
            foreach (int budget in new[] { 12_000, 50_000, 150_000, 400_000, 1 << 24 })
            {
                var counter = new StorageStop(int.MaxValue);
                using (new StorageFaultPlan(spill) { Stop = counter })
                    Write(path, config, points, new PackedBkdBuildOptions(budget, spill, ForceSpill: true));
                Assert.Equal(expected, PackedBkdTestSupport.ReadBody(path));
                Assert.Empty(Directory.EnumerateFileSystemEntries(spill));
                operations.Add(counter.Count);
            }

            // With room for the whole file, its blocks are read once. The other operations write the 313 leaves.
            Assert.Equal(operations.OrderDescending(), operations);
            Assert.InRange(operations[^1], 1, 400);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    #region Helpers

    private static void Write(string path, PackedBkdConfig config, IEnumerable<Point> points, PackedBkdBuildOptions options)
    {
        using var buffer = new PackedBkdFieldBuffer(config);
        byte[] packed = new byte[config.PackedBytesLength];
        foreach (var point in points)
        {
            for (int dimension = 0; dimension < point.Values.Length; dimension++)
                BinaryPrimitives.WriteUInt32BigEndian(packed.AsSpan(dimension * 4), point.Values[dimension]);
            buffer.Append(packed, point.Document);
        }

        PackedBkdWriter.Write(path, new Dictionary<string, PackedBkdFieldBuffer> { [Field] = buffer }, options);
    }

    private static void Check(string path, byte[] body, PackedBkdConfig config, Reference expected, string tree)
    {
        int leaves = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(12));
        Assert.True(expected.Leaves.Count == leaves, $"{tree}: {leaves} leaves, not {expected.Leaves.Count}.");
        int dimensionsStart = 32 + config.IndexedDimensions * 4 * 2;
        var splits = Enumerable.Range(0, leaves - 1).Select(index => (
            Dimension: (int)body[dimensionsStart + index],
            Value: BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(dimensionsStart + leaves - 1 + index * 4))));
        Assert.True(expected.Splits.SequenceEqual(splits), $"{tree}: different splits.");

        using var reader = PackedBkdReader.Open(path);
        reader.DeepValidate();
        var visitor = new EveryPoint();
        Assert.True(reader.Intersect(Field, ref visitor));
        Assert.True(expected.Leaves.SelectMany(static leaf => leaf).Select(Describe).SequenceEqual(visitor.Points.Select(Describe)), $"{tree}: different points or order.");
        Assert.Equal(expected.Leaves.SelectMany(static leaf => leaf).Select(static point => point.Document).Distinct().Count(), reader.GetFieldMetadata(Field).DocumentCount);
    }

    private static string Describe(Point point) => $"{string.Join(',', point.Values)} {point.Document}";

    /// <summary>Spreads whole numbers over the full range without repeating.</summary>
    private static uint Scatter(int value) => unchecked((uint)value * 2_654_435_761u);

    private static List<Point> CreatePoints(Shape shape, int count, int dimensions)
        => [.. Enumerable.Range(0, count).Select(i => new Point(
            // Out of order, repeated, and far enough apart to need every byte of the number.
            (int)(Scatter(i % (count - count / 4)) >> 1),
            [.. Enumerable.Range(0, dimensions).Select(dimension => shape switch
            {
                Shape.Even => Scatter(i * 31 + dimension * 7919 + 1),
                // The first dimension is always the widest, so the others are only split when they have been neglected.
                Shape.OneWide => dimension == 0 ? Scatter(i + 1) : Scatter(i * 17 + dimension) >> 28,
                // Each value depends on the first, so a cell is far smaller than its splits alone say.
                Shape.Together => (uint)(i * 1_000 * (dimension + 1) + (Scatter(i + dimension) >> 26)),
                Shape.FewValues => Scatter(i * 13 + dimension * 101) >> 30,
                _ => 5u,
            })]))];

    private sealed record Point(int Document, uint[] Values);

    /// <summary>Builds the tree the slow way, sorting every point at every split.</summary>
    private sealed class Reference
    {
        private readonly PackedBkdConfig _config;

        internal Reference(PackedBkdConfig config, List<Point> points)
        {
            _config = config;
            var (minimum, maximum) = Bounds(points);
            Build(points, (points.Count + config.MaxPointsPerLeaf - 1) / config.MaxPointsPerLeaf, 0, minimum, maximum, new int[config.IndexedDimensions]);
        }

        /// <summary>The splits from left to right.</summary>
        internal List<(int Dimension, uint Value)> Splits { get; } = [];
        internal List<List<Point>> Leaves { get; } = [];
        internal int NeglectedSplits { get; private set; }
        internal int TightenedSplits { get; private set; }

        private void Build(List<Point> points, int leaves, int depth, uint[] minimum, uint[] maximum, int[] splitsAbove)
        {
            if (leaves == 1)
            {
                Leaves.Add(Sort(points, first: 0));
                return;
            }

            int dimension = Choose(minimum, maximum, splitsAbove);
            // With more than two dimensions, every fourth level measures its points again.
            if (_config.IndexedDimensions > 2 && depth > 0 && depth % 4 == 0)
            {
                int before = dimension;
                (minimum, maximum) = Bounds(points);
                dimension = Choose(minimum, maximum, splitsAbove);
                if (dimension != before)
                    TightenedSplits++;
            }

            int leftLeaves = PackedBkdTreeMath.GetLeftLeafCount(leaves);
            int leftCount = leftLeaves * _config.MaxPointsPerLeaf;
            var sorted = Sort(points, dimension);
            uint value = sorted[leftCount].Values[dimension];
            uint[] leftMaximum = (uint[])maximum.Clone(), rightMinimum = (uint[])minimum.Clone();
            leftMaximum[dimension] = rightMinimum[dimension] = value;
            int[] splits = (int[])splitsAbove.Clone();
            splits[dimension]++;
            Build(sorted[..leftCount], leftLeaves, depth + 1, minimum, leftMaximum, splits);
            Splits.Add((dimension, value));
            Build(sorted[leftCount..], leaves - leftLeaves, depth + 1, rightMinimum, maximum, splits);
        }

        private int Choose(uint[] minimum, uint[] maximum, int[] splitsAbove)
        {
            var dimensions = Enumerable.Range(0, _config.IndexedDimensions).ToArray();
            int widest = dimensions.MaxBy(dimension => maximum[dimension] - minimum[dimension]);
            // A dimension split less than half as often as another goes first, if its values differ at all.
            int neglected = Array.FindIndex(dimensions, dimension => maximum[dimension] != minimum[dimension] && splitsAbove[dimension] < splitsAbove.Max() / 2);
            if (neglected < 0)
                return widest;
            if (neglected != widest)
                NeglectedSplits++;
            return neglected;
        }

        private (uint[] Minimum, uint[] Maximum) Bounds(List<Point> points)
        {
            var dimensions = Enumerable.Range(0, _config.IndexedDimensions).ToArray();
            return ([.. dimensions.Select(dimension => points.Min(point => point.Values[dimension]))], [.. dimensions.Select(dimension => points.Max(point => point.Values[dimension]))]);
        }

        /// <summary>Orders by one dimension, then the others from the first, then the document.</summary>
        private static List<Point> Sort(List<Point> points, int first)
        {
            var sorted = points.OrderBy(point => point.Values[first]);
            for (int dimension = 0; dimension < points[0].Values.Length; dimension++)
            {
                int next = dimension;
                sorted = sorted.ThenBy(point => point.Values[next]);
            }

            return [.. sorted.ThenBy(static point => point.Document)];
        }
    }

    private readonly struct EveryPoint() : IPackedBkdIntersectVisitor
    {
        internal List<Point> Points { get; } = [];

        public PackedBkdCellRelation Compare(ReadOnlySpan<byte> minimum, ReadOnlySpan<byte> maximum) => PackedBkdCellRelation.Crosses;

        public void Visit(int docId) => Assert.Fail("Every cell is crossed, so every point comes with its value.");

        public void Visit(int docId, ReadOnlySpan<byte> packedValue)
        {
            uint[] values = new uint[packedValue.Length / 4];
            for (int i = 0; i < values.Length; i++)
                values[i] = BinaryPrimitives.ReadUInt32BigEndian(packedValue[(i * 4)..]);
            Points.Add(new Point(docId, values));
        }
    }

    #endregion
}
