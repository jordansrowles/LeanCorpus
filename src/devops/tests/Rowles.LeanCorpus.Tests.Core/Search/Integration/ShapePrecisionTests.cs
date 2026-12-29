using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Shapes and points whose size, or whose neighbours, used to give the wrong answer.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class ShapePrecisionTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory(DisplayName = "Shape precision: A point does not cover a rectangle of any size")]
    [InlineData(0.00001f)]
    [InlineData(0.001f)]
    [InlineData(1f)]
    [InlineData(1e6f)]
    public void Point_DoesNotCoverARectangle(float size)
    {
        var rectangle = new XYRectangle(0, 0, size, size);
        foreach (var point in new[] { new XYPoint(100 * size, 100 * size), new XYPoint(0, 0) })
        {
            Assert.False(Matches(rectangle, SpatialRelation.Within, point));
            Assert.False(Matches(point, SpatialRelation.Contains, rectangle));
        }

        Assert.True(Matches(rectangle, SpatialRelation.Within, rectangle));
        Assert.True(Matches(rectangle, SpatialRelation.Contains, rectangle));
    }

    [Theory(DisplayName = "Shape precision: Tiles cover a rectangle until one of them is a step too small")]
    [InlineData(1, 0f, 0.01f)]
    [InlineData(2, 100f, 0.01f)]
    [InlineData(3, 0f, 1e8f)]
    [InlineData(4, 1e6f, 50f)]
    [InlineData(5, -3f, 7f)]
    public void Tiles_CoverUntilOneIsTooSmall(int seed, float start, float size)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test shapes.
        for (int round = 0; round < 25; round++)
        {
            float[] across = Cuts(random, start, size), down = Cuts(random, start, size);
            var tiles = new List<XYRectangle>();
            for (int x = 0; x + 1 < across.Length; x++)
            {
                for (int y = 0; y + 1 < down.Length; y++)
                    tiles.Add(new XYRectangle(across[x], down[y], across[x + 1], down[y + 1]));
            }

            var whole = new XYRectangle(across[0], down[0], across[^1], down[^1]);
            float middle = down[random.Next(1, down.Length - 1)];
            var line = new XYLineString([new XYPoint(across[0], middle), new XYPoint(across[^1], middle)]);
            var slanted = new XYLineString([new XYPoint(across[0], down[0]), new XYPoint(across[^1], down[^1])]);
            var cover = new XYGeometryCollection(tiles.Cast<IXYGeometry>());
            string name = $"round {round}, across {string.Join(' ', across)}, down {string.Join(' ', down)}";
            foreach (IXYGeometry part in new IXYGeometry[] { whole, line, slanted })
            {
                Assert.True(Matches(part, SpatialRelation.Within, cover), name);
                Assert.True(Matches(cover, SpatialRelation.Contains, part), name);
            }

            // One column moves back by the smallest step there is.
            int column = random.Next(1, across.Length - 1);
            float stepBack = MathF.BitDecrement(across[column]);
            var gap = new XYGeometryCollection(tiles.Select(IXYGeometry (tile) => tile.MaxX.Equals(across[column]) ? new XYRectangle(tile.MinX, tile.MinY, stepBack, tile.MaxY) : tile)); // NOSONAR: S1244, the edge is this very number.
            foreach (IXYGeometry part in new IXYGeometry[] { whole, line })
            {
                Assert.False(Matches(part, SpatialRelation.Within, gap), name);
                Assert.False(Matches(gap, SpatialRelation.Contains, part), name);
            }
        }
    }

    [Fact(DisplayName = "Shape precision: A gap that is a small part of a long line is still a gap")]
    public void SmallGap_InALongLine_IsAGap()
    {
        var line = new XYRectangle(-1e8f, 0, 1e8f, 0);
        XYGeometryCollection Cover(float gap) => new([new XYRectangle(-1e8f, 0, -gap, 0), new XYRectangle(gap, 0, 1e8f, 0)]);
        Assert.False(Matches(line, SpatialRelation.Within, Cover(0.005f)));
        Assert.True(Matches(line, SpatialRelation.Within, Cover(0f)));
    }

    [Fact(DisplayName = "Shape precision: Only the whole world contains a circle around the whole world")]
    public void WholeWorld_ContainsACircleAroundIt()
    {
        var globe = new GeoCircle(0, 0, 21_000_000);
        var halves = new GeoGeometryCollection([new GeoRectangle(-90, -180, 90, 0), new GeoRectangle(-90, 0, 90, 180)]);
        Assert.True(Matches(new GeoRectangle(-90, -180, 90, 180), SpatialRelation.Contains, globe));
        Assert.True(Matches(halves, SpatialRelation.Contains, globe));
        Assert.False(Matches(new GeoRectangle(-90, -180, 90, 179), SpatialRelation.Contains, globe));
        Assert.False(Matches(new GeoRectangle(-89, -180, 90, 180), SpatialRelation.Contains, globe));
        Assert.False(Matches(new GeoPoint(0, 0), SpatialRelation.Contains, globe));
    }

    [Theory(DisplayName = "Shape precision: Number fields named like a point's coordinates do not move it")]
    [InlineData(true)]
    [InlineData(false)]
    public void NumberFields_DoNotMoveAPoint(bool pointFirst)
    {
        string path = NextPath();
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            Schema = new IndexSchema().Add(new FieldMapping("p_lon", FieldType.Numeric) { Usage = FieldUsage.Sort }),
        }))
        {
            for (int i = 0; i < 2; i++)
            {
                IField[] fields = [new GeoPointField("p", 0, 0), new NumericField("p_lon", 90), new NumericField("p_lat", 45)];
                var document = new LeanDocument();
                foreach (var field in pointFirst ? fields : fields.Reverse())
                    document.Add(field);
                writer.AddDocument(document);
                writer.Commit();
            }
        }

        Check();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance }))
        {
            writer.ForceMerge(1);
            writer.Commit();
        }

        Check();

        void Check()
        {
            using var searcher = new IndexSearcher(directory);
            Assert.Equal(2, searcher.Count(new GeoDistanceQuery("p", 0, 0, 1)));
            Assert.Equal(0, searcher.Count(new GeoDistanceQuery("p", 0, 90, 1)));
            Assert.Equal(0, searcher.Count(new GeoDistanceQuery("p", 45, 90, 1)));
            Assert.Equal(2, searcher.Count(new GeoBoundingBoxQuery("p", -1, 1, -1, 1)));
            Assert.Equal(0, searcher.Count(new GeoBoundingBoxQuery("p", -1, 46, 80, 100)));
        }
    }

    #region Helpers

    private static float[] Cuts(Random random, float start, float size)
        => [start, .. Enumerable.Range(0, 4).Select(_ => start + size * (0.05f + 0.9f * random.NextSingle())).Distinct().Order(), start + size];

    private bool Matches(IXYGeometry value, SpatialRelation relation, IXYGeometry query)
        => Matches(new XYShapeField("s", value), new XYShapeQuery("s", relation, query));

    private bool Matches(IGeoGeometry value, SpatialRelation relation, IGeoGeometry query)
        => Matches(new LatLonShapeField("s", value), new GeoShapeQuery("s", relation, query));

    private bool Matches(IField field, Query query)
    {
        using var directory = new MMapDirectory(NextPath());
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = false }))
        {
            var document = new LeanDocument();
            document.Add(field);
            writer.AddDocument(document);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        return searcher.Count(query) == 1;
    }

    private string NextPath()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    #endregion
}
