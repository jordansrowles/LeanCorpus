using System.Numerics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Compares point searches with a check of every point. Bounds and radii are often exactly those of a point, and many
/// points lie on the poles, the Date Line or right beside each other.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class PointSearchReferenceTests : IClassFixture<PointSearchReferenceTests.Shelf>
{
    private readonly Shelf _shelf;

    public PointSearchReferenceTests(Shelf shelf) => _shelf = shelf;

    #region Geographic

    [Theory(DisplayName = "Geographic points: Boxes find the same documents as checking every point")]
    [InlineData("one")]
    [InlineData("many")]
    public void GeoBoxes_FindTheSameDocuments(string field)
    {
        var random = new Random(20261224); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 600; round++)
        {
            var (first, second) = (Pick(random, _shelf.Places), Pick(random, _shelf.Places));
            double south = Math.Min(first.Latitude, second.Latitude), north = Math.Max(first.Latitude, second.Latitude);
            double west = first.Longitude, east = second.Longitude; // West of east or not: then the box crosses the Date Line.
            var query = new GeoBoundingBoxQuery(field, south, north, west, east);
            Check($"box {south:R} to {north:R}, {west:R} to {east:R}", query, book => book.Geo[field].Any(point =>
                point.Latitude >= south && point.Latitude <= north
                && (west <= east ? point.Longitude >= west && point.Longitude <= east : point.Longitude >= west || point.Longitude <= east)));
        }
    }

    [Theory(DisplayName = "Geographic points: Circles find the same documents as measuring every point")]
    [InlineData("one")]
    [InlineData("many")]
    public void GeoCircles_FindTheSameDocuments(string field)
    {
        var random = new Random(20261225); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 1_500; round++)
        {
            var (centre, edge) = (Pick(random, _shelf.Places), Pick(random, _shelf.Places));
            double radius = random.Next(5) switch
            {
                0 => Math.Pow(10, random.NextDouble() * 8),
                1 => new[] { 0, 20_015_086.8, 20_015_087, 3e7, double.PositiveInfinity, double.Epsilon }[random.Next(6)],
                _ => Distance(centre, edge), // The document at the edge belongs to the circle.
            };
            Check($"circle {centre} {radius:R}", new GeoDistanceQuery(field, centre.Latitude, centre.Longitude, radius),
                book => book.Geo[field].Any(point => Distance(centre, point) <= radius));
        }
    }

    [Fact(DisplayName = "Geographic points: Circles reach the points furthest away on them")]
    public void GeoCircles_ReachTheirEdges()
    {
        var random = new Random(20261230); // NOSONAR: S2245, repeatable test data, not security.
        var circles = new List<(GeoPoint Centre, GeoPoint Edge)>();
        for (int i = 0; i < 4_000; i++)
        {
            // From the equator to a few metres from a pole, and from a metre to nearly reaching that pole.
            double latitude = (i % 4) switch { 0 => 0, 1 => 90 - Math.Pow(10, -random.NextDouble() * 5), _ => random.NextDouble() * 89 } * (i % 8 < 4 ? 1 : -1);
            double longitude = random.NextDouble() * 360 - 180;
            double radians = double.DegreesToRadians(latitude), room = Math.PI / 2 - Math.Abs(radians);
            double radius = room * Math.Pow(10, -random.NextDouble() * 5) * 0.999999;
            double turn = double.RadiansToDegrees(Math.Asin(Math.Min(1, Math.Sin(radius) / Math.Cos(radians)))) * (random.Next(2) == 0 ? 1 : -1);
            double edge = double.RadiansToDegrees(Math.Asin(Math.Clamp(Math.Sin(radians) / Math.Cos(radius), -1, 1)));
            circles.Add((new GeoPoint(latitude, longitude), new GeoPoint(edge, longitude + turn > 180 ? longitude + turn - 360 : longitude + turn < -180 ? longitude + turn + 360 : longitude + turn)));
        }

        // Due north or south, and in half of these across the pole.
        for (int i = 0; i < 2_000; i++)
        {
            double latitude = random.NextDouble() * 178 - 89, longitude = random.NextDouble() * 360 - 180;
            double room = latitude > 0 ? 90 - latitude : 90 + latitude;
            double edge = i % 2 == 0 ? latitude + Math.CopySign(room * Math.Pow(10, -random.NextDouble() * 5), latitude) : Math.CopySign(90 - room * random.NextDouble(), latitude);
            circles.Add((new GeoPoint(latitude, longitude), new GeoPoint(edge, i % 2 == 0 ? longitude : longitude - Math.CopySign(180, longitude))));
        }

        // Nearly the whole world, up to a point close to the opposite pole.
        for (int i = 0; i < 400; i++)
            circles.Add((new GeoPoint(i % 2 == 0 ? 90 : -90, random.NextDouble() * 360 - 180), new GeoPoint((90 - Math.Pow(10, -random.NextDouble() * 9)) * (i % 2 == 0 ? -1 : 1), random.NextDouble() * 360 - 180)));

        using var fixture = new TestDirectoryFixture();
        using var directory = new MMapDirectory(fixture.Path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { BKDMaxLeafSize = 4 }))
        {
            for (int i = 0; i < circles.Count; i++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", $"{i}"));
                document.Add(new GeoPointField("one", circles[i].Edge.Latitude, circles[i].Edge.Longitude));
                document.Add(new GeoPointField("many", circles[i].Edge.Latitude, circles[i].Edge.Longitude));
                document.Add(new GeoPointField("many", -circles[i].Centre.Latitude, 0));
                document.Add(new LatLonShapeField("shape", circles[i].Edge));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        for (int i = 0; i < circles.Count; i++)
        {
            var (centre, edge) = circles[i];
            foreach (string field in new[] { "one", "many" })
            {
                var circle = new GeoDistanceQuery(field, centre.Latitude, centre.Longitude, Distance(centre, edge));
                var query = new BooleanQuery.Builder().Add(circle, Occur.Must).Add(new TermQuery("id", $"{i}"), Occur.Must).Build();
                Assert.True(searcher.Count(query) == 1, $"{field}: {edge} is missing from the circle around {centre}");
            }

            // Shapes hold rounded coordinates.
            var rounded = new GeoPoint(GeoEncodingUtils.DecodeLat(GeoEncodingUtils.EncodeLat(edge.Latitude)), GeoEncodingUtils.DecodeLon(GeoEncodingUtils.EncodeLon(edge.Longitude)));
            var shape = new GeoShapeQuery("shape", i % 3 == 0 ? SpatialRelation.Intersects : SpatialRelation.Within, new GeoCircle(centre.Latitude, centre.Longitude, Distance(centre, rounded)));
            Assert.True(searcher.Count(new BooleanQuery.Builder().Add(shape, Occur.Must).Add(new TermQuery("id", $"{i}"), Occur.Must).Build()) == 1, $"The shape at {rounded} is missing from the circle around {centre}");
        }
    }

    [Theory(DisplayName = "Geographic points: Sorting by distance gives the same order as measuring every point")]
    [InlineData("one")]
    [InlineData("many")]
    public void GeoNearest_GivesTheSameOrder(string field)
    {
        var random = new Random(20261226); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 150; round++)
        {
            var centre = Pick(random, _shelf.Places);
            CheckOrder($"{centre}", random, descending => SortField.GeoDistance(field, centre, descending),
                book => [.. book.Geo[field].Select(point => Distance(centre, point))]);
        }
    }

    [Fact(DisplayName = "Geographic points: Sorting by distance is right for points centimetres apart")]
    public void GeoNearest_IsRightForVeryClosePoints()
    {
        var random = new Random(20261231); // NOSONAR: S2245, repeatable test data, not security.
        GeoPoint[] centres = [new(0, 0), new(51.5074, -0.1278), new(-33.9, 151.2), new(89.9999, 20), new(12, 179.9999999), new(-90, 0)];
        var points = new List<GeoPoint>();
        for (int i = 0; i < 6_000; i++)
            points.Add(Near(random, centres[i % centres.Length], Math.Pow(10, -4 - random.NextDouble() * 5)));

        using var fixture = new TestDirectoryFixture();
        using var directory = new MMapDirectory(fixture.Path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { BKDMaxLeafSize = 4 }))
        {
            foreach (var point in points)
            {
                var document = new LeanDocument();
                document.Add(new GeoPointField("one", point.Latitude, point.Longitude));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        for (int round = 0; round < 600; round++)
        {
            var origin = Near(random, centres[round % centres.Length], Math.Pow(10, -4 - random.NextDouble() * 6));
            int count = random.Next(1, 20);
            double[] expected = [.. points.Select(point => Distance(origin, point)).Order().Take(count)];
            var found = searcher.Search(new MatchAllDocsQuery(), count, SortField.GeoDistance("one", origin)).ScoreDocs;
            Assert.True(expected.SequenceEqual(found.Select(hit => Distance(origin, points[hit.DocId]))),
                $"round {round}, {origin}: expected {string.Join(' ', expected)}, found {string.Join(' ', found.Select(hit => Distance(origin, points[hit.DocId])))}");
        }
    }

    private static GeoPoint Near(Random random, GeoPoint centre, double degrees) => new(
        Math.Clamp(centre.Latitude + (random.NextDouble() * 2 - 1) * degrees, -90, 90),
        Math.Clamp(centre.Longitude + (random.NextDouble() * 2 - 1) * degrees, -180, 180));

    private static double Distance(GeoPoint first, GeoPoint second)
        => GeoEncodingUtils.HaversineDistance(first.Latitude, first.Longitude, second.Latitude, second.Longitude);

    #endregion

    #region Planar

    [Fact(DisplayName = "Planar points: Boxes find the same documents as checking every point")]
    public void XYBoxes_FindTheSameDocuments()
    {
        var random = new Random(20261227); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 600; round++)
        {
            var (first, second) = (Pick(random, _shelf.Spots), Pick(random, _shelf.Spots));
            var box = new XYRectangle(MathF.Min(first.X, second.X), MathF.Min(first.Y, second.Y), MathF.Max(first.X, second.X), MathF.Max(first.Y, second.Y));
            Check($"{box}", new XYBoundingBoxQuery("spot", box),
                book => book.Spots.Any(point => point.X >= box.MinX && point.X <= box.MaxX && point.Y >= box.MinY && point.Y <= box.MaxY));
        }
    }

    [Fact(DisplayName = "Planar points: Circles find the same documents as measuring every point")]
    public void XYCircles_FindTheSameDocuments()
    {
        var random = new Random(20261228); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 1_500; round++)
        {
            var (centre, edge) = (Pick(random, _shelf.Spots), Pick(random, _shelf.Spots));
            float radius = random.Next(5) == 0 ? new[] { 0, 1, 5, 1e10f, float.MaxValue, float.Epsilon }[random.Next(6)] : (float)Math.Min(Distance(centre, edge), float.MaxValue);
            Check($"circle {centre} {radius:R}", new XYDistanceQuery("spot", centre, radius), book => Within(book.Spots, centre, radius));
        }
    }

    /// <summary>
    /// Whether a point is in the circle, worked out without rounding. Null when all are outside but one is closer to it
    /// than a double can tell: searches may find that document or not.
    /// </summary>
    private static bool? Within(XYPoint[] points, XYPoint centre, float radius)
    {
        BigInteger square = BigInteger.Pow(Whole(radius), 2);
        bool close = false;
        foreach (var point in points)
        {
            var distance = BigInteger.Pow(Whole(point.X) - Whole(centre.X), 2) + BigInteger.Pow(Whole(point.Y) - Whole(centre.Y), 2);
            if (distance <= square)
                return true;
            close |= (distance - square) * 1_000_000_000_000 < square;
        }

        return close ? null : false;

        // Every float is a multiple of the smallest one.
        static BigInteger Whole(float value) => new BigInteger((double)value * Math.Pow(2, 149));
    }

    [Fact(DisplayName = "Planar points: Sorting by distance gives the same order as measuring every point")]
    public void XYNearest_GivesTheSameOrder()
    {
        var random = new Random(20261229); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 150; round++)
        {
            var centre = Pick(random, _shelf.Spots);
            CheckOrder($"{centre}", random, descending => SortField.XYDistance("spot", centre, descending), book => [.. book.Spots.Select(point => Distance(centre, point))]);
        }
    }

    private static double Distance(XYPoint first, XYPoint second)
    {
        double x = (double)second.X - first.X, y = (double)second.Y - first.Y;
        return Math.Sqrt(x * x + y * y);
    }

    #endregion

    #region Helpers

    private static T Pick<T>(Random random, IReadOnlyList<T> values) => values[random.Next(values.Count)];

    private void Check(string name, Query query, Func<Book, bool?> matches)
    {
        query.Boost = 2.5f;
        var results = _shelf.Searcher.Search(query, _shelf.Books.Count);
        int[] expected = [.. _shelf.Books.Where(book => !book.Deleted && (matches(book) ?? results.ScoreDocs.Any(hit => hit.DocId == book.Id))).Select(book => book.Id)];
        int[] found = [.. results.ScoreDocs.Select(hit => hit.DocId).Order()];
        Assert.True(expected.SequenceEqual(found), $"{name}: missed {string.Join(' ', expected.Except(found))}, wrongly found {string.Join(' ', found.Except(expected))}");
        Assert.Equal(expected.Length, results.TotalHits);
        Assert.All(results.ScoreDocs, hit => Assert.Equal(2.5f, hit.Score));
        Assert.Equal(expected.Length, _shelf.Searcher.Count(query));

        var even = new BooleanQuery.Builder().Add(query, Occur.Must).Add(new TermQuery("kind", "even"), Occur.Must).Build();
        Assert.Equal(expected.Where(id => id % 2 == 0), _shelf.Searcher.Search(even, _shelf.Books.Count).ScoreDocs.Select(hit => hit.DocId).Order());
    }

    /// <summary>The nearest point of a document counts, and documents without one come last. Equal documents keep their order.</summary>
    private void CheckOrder(string name, Random random, Func<bool, SortField> sort, Func<Book, double[]> distances)
    {
        bool descending = random.Next(3) == 0, filtered = random.Next(2) == 0;
        int count = random.Next(4) == 0 ? _shelf.Books.Count : random.Next(1, 30);
        var books = _shelf.Books.Where(book => !book.Deleted && (!filtered || book.Id % 2 == 0)).Select(book => (book.Id, Distances: distances(book))).ToArray();
        var found = books.Where(book => book.Distances.Length > 0).Select(book => (book.Id, Nearest: book.Distances.Min()));
        int[] expected =
        [
            .. (descending ? found.OrderByDescending(book => book.Nearest) : found.OrderBy(book => book.Nearest)).ThenBy(book => book.Id).Select(book => book.Id),
            .. books.Where(book => book.Distances.Length == 0).Select(book => book.Id),
        ];
        Query query = filtered ? new TermQuery("kind", "even") : new MatchAllDocsQuery();

        var results = _shelf.Searcher.Search(query, count, sort(descending));
        Assert.Equal(expected.Length, results.TotalHits);
        Assert.True(expected.Take(count).SequenceEqual(results.ScoreDocs.Select(hit => hit.DocId)),
            $"{name}, descending {descending}, first {count}: expected {string.Join(' ', expected.Take(count))}, found {string.Join(' ', results.ScoreDocs.Select(hit => hit.DocId))}");
    }

    internal sealed record Book(int Id, bool Deleted, Dictionary<string, GeoPoint[]> Geo, XYPoint[] Spots);

    public sealed class Shelf : IDisposable
    {
        private readonly TestDirectoryFixture _fixture = new();
        private readonly MMapDirectory _directory;

        public Shelf()
        {
            var random = new Random(5); // NOSONAR: S2245, repeatable test data, not security.
            double[] latitudes = [-90, 90, 0, -0.0, 89.9999999, -89.9999999, 51.5074, Math.BitIncrement(51.5074), Math.BitDecrement(51.5074)];
            double[] longitudes = [-180, 180, 0, -0.0, 179.9999999, -179.9999999, -0.1278, Math.BitIncrement(-0.1278), Math.BitDecrement(-0.1278)];
            float[] planar = [0, -0f, 1, -1, 3, 4, 1e10f, -1e10f, float.MaxValue, -float.MaxValue, float.Epsilon, 100, MathF.BitIncrement(100), MathF.BitDecrement(100)];
            for (int i = 0; i < 160; i++)
            {
                Places.Add(new GeoPoint(random.Next(2) == 0 ? Pick(random, latitudes) : random.NextDouble() * 180 - 90, random.Next(2) == 0 ? Pick(random, longitudes) : random.NextDouble() * 360 - 180));
                Spots.Add(new XYPoint(random.Next(2) == 0 ? Pick(random, planar) : random.NextSingle() * 20 - 10, random.Next(2) == 0 ? Pick(random, planar) : random.NextSingle() * 20 - 10));
            }

            _directory = new MMapDirectory(_fixture.Path);
            using (var writer = new IndexWriter(_directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance, BKDMaxLeafSize = 4 }))
            {
                for (int i = 0; i < 240; i++)
                {
                    var book = new Book(i, i % 17 == 4, new()
                    {
                        ["one"] = [.. Enumerable.Range(0, Math.Min(random.Next(8), 1)).Select(_ => Pick(random, Places))],
                        ["many"] = [.. Enumerable.Range(0, random.Next(4)).Select(_ => Pick(random, Places))],
                    }, [.. Enumerable.Range(0, random.Next(4)).Select(_ => Pick(random, Spots))]);
                    Books.Add(book);
                    var document = new LeanDocument();
                    document.Add(new StringField("id", $"{i}"));
                    document.Add(new StringField("kind", i % 2 == 0 ? "even" : "odd"));
                    foreach (var (field, points) in book.Geo)
                        foreach (var point in points)
                            document.Add(new GeoPointField(field, point.Latitude, point.Longitude));
                    foreach (var point in book.Spots)
                        document.Add(new XYPointField("spot", point.X, point.Y));
                    writer.AddDocument(document);
                    if (i % 80 == 79)
                        writer.Commit();
                }

                foreach (var book in Books.Where(book => book.Deleted))
                    writer.DeleteDocuments(new TermQuery("id", $"{book.Id}"));
                writer.Commit();
            }

            Searcher = new IndexSearcher(_directory);
        }

        internal List<GeoPoint> Places { get; } = [];
        internal List<XYPoint> Spots { get; } = [];
        internal List<Book> Books { get; } = [];
        internal IndexSearcher Searcher { get; }

        public void Dispose()
        {
            Searcher.Dispose();
            _directory.Dispose();
            _fixture.Dispose();
        }
    }

    #endregion
}
