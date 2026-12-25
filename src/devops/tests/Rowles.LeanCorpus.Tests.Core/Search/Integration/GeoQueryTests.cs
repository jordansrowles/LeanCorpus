using Rowles.LeanCorpus.Codecs.PackedBkd;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Store;
using Xunit;

namespace Rowles.LeanCorpus.Tests.Core.Search.Geo;

/// <summary>
/// Contains unit tests for Geo Query.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class GeoQueryTests : IDisposable
{
    private readonly string _dir = RepositoryTemporaryStorage.NewPath("tests", "leancorpus_geo_");

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    /// <summary>
    /// Builds an index with well-known cities at known coordinates.
    /// </summary>
    private void IndexCities(int maxLeafSize = 512)
    {
        var dir = new MMapDirectory(_dir);
        using var writer = new IndexWriter(dir, new IndexWriterConfig { BKDMaxLeafSize = maxLeafSize });

        AddCity(writer, "London", 51.5074, -0.1278);
        AddCity(writer, "Paris", 48.8566, 2.3522);
        AddCity(writer, "New York", 40.7128, -74.0060);
        AddCity(writer, "Tokyo", 35.6762, 139.6503);
        AddCity(writer, "Sydney", -33.8688, 151.2093);

        writer.Commit();
    }

    [Fact(DisplayName = "Geo point field writes packed longitude and latitude beside legacy data")]
    public void GeoPointField_WritesPackedCompanionAndPreservesLegacyRepresentations()
    {
        IndexCities();

        string packedPath = Assert.Single(System.IO.Directory.GetFiles(_dir, "*.pbkd"));
        Assert.NotEmpty(System.IO.Directory.GetFiles(_dir, "*.bkd"));
        using var reader = PackedBkdReader.Open(packedPath);

        Assert.True(reader.HasField("location"));
        PackedBkdFieldMetadata metadata = reader.GetFieldMetadata("location");
        Assert.Equal(PackedBkdConfig.Point2D(), metadata.Config);
        Assert.Equal(5, metadata.PointCount);
        Assert.Equal(5, metadata.DocumentCount);

        var visitor = new CapturePackedValuesVisitor();
        Assert.True(reader.Intersect("location", ref visitor));
        Assert.Equal(5, visitor.Values.Count);

        byte[] expectedLondon = new byte[8];
        GeoEncodingUtils.WriteLonSortable(-0.1278, expectedLondon);
        GeoEncodingUtils.WriteLatSortable(51.5074, expectedLondon.AsSpan(4));
        Assert.Contains(visitor.Values, value => value.AsSpan().SequenceEqual(expectedLondon));

        // The additive packed field does not replace the legacy numeric-backed query path.
        using var directory = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(2, searcher.Search(
            new GeoBoundingBoxQuery("location", 47.0, 53.0, -2.0, 4.0),
            10,
            TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Geo packed point leaves use the configured BKD leaf size")]
    public void GeoPointField_UsesConfiguredPackedBkdLeafSize()
    {
        IndexCities(maxLeafSize: 2);

        using var reader = PackedBkdReader.Open(Assert.Single(System.IO.Directory.GetFiles(_dir, "*.pbkd")));
        PackedBkdFieldMetadata metadata = reader.GetFieldMetadata("location");

        Assert.Equal(2, metadata.Config.MaxPointsPerLeaf);
        Assert.Equal(3, metadata.LeafCount);
    }

    private static void AddCity(IndexWriter writer, string name, double lat, double lon)
    {
        var doc = new LeanDocument();
        doc.Add(new StringField("city", name));
        doc.Add(new GeoPointField("location", lat, lon));
        writer.AddDocument(doc);
    }

    private static void AddGeoPoint(IndexWriter writer, double latitude, double longitude)
    {
        var document = new LeanDocument();
        document.Add(new GeoPointField("location", latitude, longitude));
        writer.AddDocument(document);
    }

    private static void AddLegacyGeoPoint(IndexWriter writer, double latitude, double longitude)
    {
        var document = new LeanDocument();
        document.Add(new NumericField("location_lat", latitude, stored: false));
        document.Add(new NumericField("location_lon", longitude, stored: false));
        writer.AddDocument(document);
    }

    /// <summary>
    /// Verifies the Bounding Box: Returns Points Inside Box scenario.
    /// </summary>
    [Fact(DisplayName = "Bounding Box: Returns Points Inside Box")]
    public void BoundingBox_ReturnsPointsInsideBox()
    {
        IndexCities();
        var dir = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(dir);

        // Box covering Western Europe (London + Paris)
        var query = new GeoBoundingBoxQuery("location", 47.0, 53.0, -2.0, 4.0);
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        Assert.Equal(2, results.TotalHits);
    }

    /// <summary>
    /// Verifies the Bounding Box: Empty Region Returns No Hits scenario.
    /// </summary>
    [Fact(DisplayName = "Bounding Box: Empty Region Returns No Hits")]
    public void BoundingBox_EmptyRegion_ReturnsNoHits()
    {
        IndexCities();
        var dir = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(dir);

        // Box over middle of Pacific
        var query = new GeoBoundingBoxQuery("location", 0.0, 1.0, -170.0, -169.0);
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        Assert.Equal(0, results.TotalHits);
    }

    [Fact(DisplayName = "Geo bounding box splits dateline ranges and deduplicates multi-valued documents")]
    public void BoundingBox_DatelineCrossingIsInclusiveAndDeduplicates()
    {
        using (var directory = new MMapDirectory(_dir))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { BKDMaxLeafSize = 2 }))
        {
            var multiValued = new LeanDocument();
            multiValued.Add(new GeoPointField("location", 0, 180));
            multiValued.Add(new GeoPointField("location", 0, -180));
            writer.AddDocument(multiValued);

            AddGeoPoint(writer, 1, 170);
            AddGeoPoint(writer, -1, -170);
            AddGeoPoint(writer, 0, 0);
            writer.Commit();
        }

        using var searchDirectory = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(searchDirectory);
        var results = searcher.Search(
            new GeoBoundingBoxQuery("location", -1, 1, 170, -170),
            10,
            TestContext.Current.CancellationToken);

        Assert.Equal(3, results.TotalHits);
    }

    [Fact(DisplayName = "Geo queries dispatch across legacy and packed data merged into one segment")]
    public void GeoQueries_MixedLegacyAndPackedSegmentsReturnBothPointSets()
    {
        using (var directory = new MMapDirectory(_dir))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            AddLegacyGeoPoint(writer, 51.5074, -0.1278);
            writer.Commit();
        }

        Assert.Empty(System.IO.Directory.GetFiles(_dir, "*.pbkd"));

        foreach (string packedFile in System.IO.Directory.GetFiles(_dir, "*.pbkd"))
            File.Delete(packedFile);

        using (var directory = new MMapDirectory(_dir))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            AddGeoPoint(writer, 35.6762, 139.6503);
            writer.ForceMerge(1);
            writer.Commit();
        }

        Assert.Single(System.IO.Directory.GetFiles(_dir, "*.pbkd"));

        using var searchDirectory = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(searchDirectory);
        var world = searcher.Search(
            new GeoBoundingBoxQuery("location", -90, 90, -180, 180),
            10,
            TestContext.Current.CancellationToken);
        var legacyDistance = searcher.Search(
            new GeoDistanceQuery("location", 51.5074, -0.1278, 1),
            10,
            TestContext.Current.CancellationToken);
        var packedDistance = searcher.Search(
            new GeoDistanceQuery("location", 35.6762, 139.6503, 0),
            10,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, world.TotalHits);
        Assert.Equal(1, legacyDistance.TotalHits);
        Assert.Equal(1, packedDistance.TotalHits);
    }

    [Fact(DisplayName = "Geo distance uses exact radius checks across the dateline and near a pole")]
    public void GeoDistance_ZeroRadiusAndPolarDatelineBoundsAreExact()
    {
        using (var directory = new MMapDirectory(_dir))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { BKDMaxLeafSize = 2 }))
        {
            AddGeoPoint(writer, 89.9, 179.9);
            AddGeoPoint(writer, 89.9, -179.9);
            AddGeoPoint(writer, 89.9, -0.1);
            AddGeoPoint(writer, -89.9, 0);
            writer.Commit();
        }

        using var searchDirectory = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(searchDirectory);
        var exact = searcher.Search(
            new GeoDistanceQuery("location", 89.9, 179.9, 0),
            10,
            TestContext.Current.CancellationToken);
        var polar = searcher.Search(
            new GeoDistanceQuery("location", 89.9, 179.9, 25_000),
            10,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, exact.TotalHits);
        Assert.Equal(3, polar.TotalHits);
    }

    /// <summary>
    /// Verifies the Geo Distance: Finds Cities Within Radius scenario.
    /// </summary>
    [Fact(DisplayName = "Geo Distance: Finds Cities Within Radius")]
    public void GeoDistance_FindsCitiesWithinRadius()
    {
        IndexCities();
        var dir = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(dir);

        // 400km radius from London should include London, possibly Paris (~340km).
        var query = new GeoDistanceQuery("location", 51.5074, -0.1278, 400_000.0);
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        Assert.True(results.TotalHits >= 1, "Should find at least London");
        Assert.True(results.TotalHits <= 2, "Should find at most London and Paris");
    }

    /// <summary>
    /// Verifies the Geo Distance: Small Radius Finds Only Exact City scenario.
    /// </summary>
    [Fact(DisplayName = "Geo Distance: Small Radius Finds Only Exact City")]
    public void GeoDistance_SmallRadius_FindsOnlyExactCity()
    {
        IndexCities();
        var dir = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(dir);

        // 10km radius centred exactly on Tokyo
        var query = new GeoDistanceQuery("location", 35.6762, 139.6503, 10_000.0);
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        Assert.Equal(1, results.TotalHits);
    }

    /// <summary>
    /// Verifies the Geo Distance: Large Radius Finds Multiple Cities scenario.
    /// </summary>
    [Fact(DisplayName = "Geo Distance: Large Radius Finds Multiple Cities")]
    public void GeoDistance_LargeRadius_FindsMultipleCities()
    {
        IndexCities();
        var dir = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(dir);

        // 10,000km radius from centre of Atlantic should reach London, Paris and New York.
        var query = new GeoDistanceQuery("location", 45.0, -30.0, 10_000_000.0);
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        Assert.True(results.TotalHits >= 3, $"Expected ≥3 hits, got {results.TotalHits}");
    }

    /// <summary>
    /// Verifies the Geo Point Field: Stored Field Round-trip scenario.
    /// </summary>
    [Fact(DisplayName = "Geo Point Field: Stored Field Round-trip")]
    public void GeoPointField_StoredFieldRoundTrip()
    {
        IndexCities();
        var dir = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(dir);

        // Find Tokyo via tight bounding box
        var query = new GeoBoundingBoxQuery("location", 35.0, 36.0, 139.0, 140.0);
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);

        var stored = searcher.GetStoredFields(results.ScoreDocs[0].DocId);
        Assert.True(stored.ContainsKey("location"), "Stored field should contain the geo point");
    }

    /// <summary>
    /// Verifies the Geo Encoding Utils: Haversine Distance Known Pair scenario.
    /// </summary>
    [Fact(DisplayName = "Geo Encoding Utils: Haversine Distance Known Pair")]
    public void GeoEncodingUtils_HaversineDistance_KnownPair()
    {
        // London to Paris: ~343km
        double dist = GeoEncodingUtils.HaversineDistance(51.5074, -0.1278, 48.8566, 2.3522);
        Assert.InRange(dist, 340_000, 350_000);
    }

    /// <summary>
    /// Verifies the Geo Encoding Utils: Encode Decode Lat Round Trips scenario.
    /// </summary>
    [Fact(DisplayName = "Geo Encoding Utils: Encode Decode Lat Round Trips")]
    public void GeoEncodingUtils_EncodeDecodeLat_RoundTrips()
    {
        double lat = 51.5074;
        int encoded = GeoEncodingUtils.EncodeLat(lat);
        // The 180 degree range is spread evenly over the 32-bit integers.
        Assert.Equal(1229014435, encoded);
        Assert.Equal(int.MinValue, GeoEncodingUtils.EncodeLat(-90));
        Assert.Equal(int.MaxValue, GeoEncodingUtils.EncodeLat(90));
        double decoded = GeoEncodingUtils.DecodeLat(encoded);
        Assert.InRange(decoded, lat - 0.001, lat + 0.001);
    }

    /// <summary>
    /// Verifies the Geo Encoding Utils: Encode Decode Lon Round Trips scenario.
    /// </summary>
    [Fact(DisplayName = "Geo Encoding Utils: Encode Decode Lon Round Trips")]
    public void GeoEncodingUtils_EncodeDecodeLon_RoundTrips()
    {
        double lon = -0.1278;
        int encoded = GeoEncodingUtils.EncodeLon(lon);
        // The 360 degree range is spread evenly over the 32-bit integers.
        Assert.Equal(-1524714, encoded);
        Assert.Equal(int.MinValue, GeoEncodingUtils.EncodeLon(-180));
        Assert.Equal(int.MaxValue, GeoEncodingUtils.EncodeLon(180));
        double decoded = GeoEncodingUtils.DecodeLon(encoded);
        Assert.InRange(decoded, lon - 0.001, lon + 0.001);
    }

    private struct CapturePackedValuesVisitor : IPackedBkdIntersectVisitor
    {
        internal List<byte[]> Values { get; }

        public CapturePackedValuesVisitor()
            => Values = [];

        public PackedBkdCellRelation Compare(ReadOnlySpan<byte> minimum, ReadOnlySpan<byte> maximum)
            => PackedBkdCellRelation.Crosses;

        public void Visit(int docId)
            => throw new InvalidOperationException("A crossing query must receive packed values.");

        public void Visit(int docId, ReadOnlySpan<byte> packedValue)
            => Values.Add(packedValue.ToArray());
    }
}
