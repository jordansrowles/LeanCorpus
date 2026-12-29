using Rowles.LeanCorpus.Codecs.PackedBkd;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Search.XY;
using Xunit;

namespace Rowles.LeanCorpus.Tests.AOTSmoke;

public sealed class PackedBkdSmokeTests
{
    [Fact]
    public void SpatialPointQueriesAndNearestSortsRunUnderNativeAot()
    {
        string directoryPath = RepositoryTemporaryStorage.NewPath("aot", "lc-aot-spatial-");
        Directory.CreateDirectory(directoryPath);
        try
        {
            using (var directory = new MMapDirectory(directoryPath))
            using (var writer = new IndexWriter(directory, new IndexWriterConfig { BKDMaxLeafSize = 2 }))
            {
                for (int i = 0; i < 16; i++)
                {
                    var document = new LeanDocument();
                    document.Add(new GeoPointField("location", 0, 15 - i));
                    document.Add(new XYPointField("position", 15 - i, 0));
                    writer.AddDocument(document);
                }
                writer.Commit();
            }

            using var searchDirectory = new MMapDirectory(directoryPath);
            using var searcher = new IndexSearcher(searchDirectory);
            CancellationToken cancellationToken = TestContext.Current.CancellationToken;
            var query = new MatchAllDocsQuery();
            TopDocs geoNearest = searcher.Search(query, 4, SortField.GeoDistance("location", new GeoPoint(0, 0)));
            TopDocs xyNearest = searcher.Search(query, 4, SortField.XYDistance("position", new XYPoint(0, 0)));
            TopDocs geoRadius = searcher.Search(new GeoDistanceQuery("location", 0, 0, 2_000_000), 20, cancellationToken);
            TopDocs xyRadius = searcher.Search(new XYDistanceQuery("position", new XYPoint(0, 0), 2), 20, cancellationToken);
            TopDocs geoBounds = searcher.Search(new GeoBoundingBoxQuery("location", -1, 1, 0, 3), 20, cancellationToken);
            TopDocs xyBounds = searcher.Search(new XYBoundingBoxQuery("position", new XYRectangle(0, -1, 3, 1)), 20, cancellationToken);

            Assert.Equal([15, 14, 13, 12], geoNearest.ScoreDocs.Select(static hit => hit.DocId));
            Assert.Equal([15, 14, 13, 12], xyNearest.ScoreDocs.Select(static hit => hit.DocId));
            Assert.Equal(16, geoRadius.TotalHits);
            Assert.Equal(3, xyRadius.TotalHits);
            Assert.Equal(4, geoBounds.TotalHits);
            Assert.Equal(4, xyBounds.TotalHits);
        }
        finally
        {
            if (Directory.Exists(directoryPath))
                Directory.Delete(directoryPath, recursive: true);
        }
    }

    [Fact]
    public void PackedBkdRoundTripsUnderNativeAot()
    {
        string directory = RepositoryTemporaryStorage.NewPath("aot", "lc-aot-packed-bkd-");
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "points.pbkd");
            using var buffer = new PackedBkdFieldBuffer(PackedBkdConfig.Point2D(maxPointsPerLeaf: 2));
            Append(buffer, 0, 5, 0);
            Append(buffer, 1, -2.5f, 1);
            PackedBkdWriter.Write(path, new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer });

            using var reader = PackedBkdReader.Open(path);
            var visitor = new VisitAllVisitor();
            Assert.True(reader.Intersect("location", ref visitor));
            Assert.Equal([(0, 0f, 5f), (1, 1f, -2.5f)], visitor.Points.Order());
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void GeoAndXYShapeIndexingAndRelationsRunUnderNativeAot()
    {
        string directoryPath = RepositoryTemporaryStorage.NewPath("aot", "lc-aot-shapes-");
        Directory.CreateDirectory(directoryPath);
        try
        {
            var xyCollection = new XYGeometryCollection(
            [
                new XYRectangle(0, 0, 4, 4),
                new XYRectangle(6, 0, 10, 4),
            ]);
            var geoPolygon = new GeoPolygon(
            [
                new GeoPoint(-10, 170), new GeoPoint(-10, -170),
                new GeoPoint(10, -170), new GeoPoint(10, 170),
            ],
            [[
                new GeoPoint(-2, 175), new GeoPoint(-2, -175),
                new GeoPoint(2, -175), new GeoPoint(2, 175),
            ]]);

            using (var directory = new MMapDirectory(directoryPath))
            using (var writer = new IndexWriter(directory, new IndexWriterConfig
            {
                BKDMaxLeafSize = 2,
                UseCompoundFile = true,
                // Numeric aggregations read the rank field's doc values.
                Schema = new IndexSchema { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet },
            }))
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", "shape"));
                document.Add(new LatLonShapeField("geo", geoPolygon));
                document.Add(new XYShapeField("xy", xyCollection));
                writer.AddDocument(document);
                writer.Commit();
            }

            using var searchDirectory = new MMapDirectory(directoryPath);
            using var searcher = new IndexSearcher(searchDirectory, new IndexSearcherConfig { ParallelSearch = false });
            CancellationToken cancellationToken = TestContext.Current.CancellationToken;
            TopDocs geoPoint = searcher.Search(
                new GeoShapeQuery("geo", SpatialRelation.Intersects, new GeoPoint(5, -180)),
                10,
                cancellationToken);
            TopDocs geoCircle = searcher.Search(
                new GeoShapeQuery("geo", SpatialRelation.Intersects, new GeoCircle(5, 179.5, 100_000)),
                10,
                cancellationToken);
            TopDocs xyCollectionContains = searcher.Search(
                new XYShapeQuery("xy", SpatialRelation.Contains, xyCollection),
                10,
                cancellationToken);

            Assert.Equal(1, geoPoint.TotalHits);
            Assert.Equal(1, geoCircle.TotalHits);
            Assert.Equal(1, xyCollectionContains.TotalHits);
            var part = new XYRectangle(1, 1, 2, 2);
            Assert.Equal(1, searcher.Search(new XYShapeQuery("xy", SpatialRelation.Contains, part), 10, cancellationToken).TotalHits);
            Assert.Equal(0, searcher.Search(new XYShapeQuery("xy", SpatialRelation.Within, part), 10, cancellationToken).TotalHits);
        }
        finally
        {
            if (Directory.Exists(directoryPath))
                Directory.Delete(directoryPath, recursive: true);
        }
    }

    [Fact]
    public void SpatialUtilitiesShapeMetadataAndAggregationsRunUnderNativeAot()
    {
        const string geoPolygonText = "POLYGON ((170 -10, -170 -10, -170 10, 170 10, 170 -10))";
        const string xyPolygonText = "POLYGON ((0 0, 4 0, 4 4, 0 4, 0 0))";
        GeoPolygon geoPolygon = Assert.IsType<GeoPolygon>(WktReader.ParseGeo(geoPolygonText));
        XYPolygon xyPolygon = Assert.IsType<XYPolygon>(WktReader.ParseXY(xyPolygonText));
        Assert.IsType<GeoPolygon>(WktReader.ParseGeo(WktWriter.Write(geoPolygon)));
        Assert.IsType<XYPolygon>(WktReader.ParseXY(WktWriter.Write(xyPolygon)));

        var geoLine = Assert.IsType<GeoLineString>(WktReader.ParseGeo("LINESTRING (179 0, 180 0.01, -179 0)"));
        var xyLine = Assert.IsType<XYLineString>(WktReader.ParseXY("LINESTRING (0 0, 1 0.1, 2 0)"));
        Assert.True(GeoSimplifier.Simplify(geoLine, 1_500).Points.Count >= 2);
        Assert.True(XYSimplifier.Simplify(xyLine, 0.2f).Points.Count >= 2);

        string directoryPath = RepositoryTemporaryStorage.NewPath("aot", "lc-aot-spatial-metadata-");
        Directory.CreateDirectory(directoryPath);
        try
        {
            using (var directory = new MMapDirectory(directoryPath))
            using (var writer = new IndexWriter(directory, new IndexWriterConfig
            {
                BKDMaxLeafSize = 2,
                UseCompoundFile = true,
                // Numeric aggregations read the rank field's doc values.
                Schema = new IndexSchema { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet },
            }))
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", "spatial"));
                document.Add(new NumericField("rank", 7));
                document.Add(new GeoPointField("location", 0, 179.9));
                document.Add(new XYPointField("position", 1, 1));
                document.Add(new LatLonShapeField("geo", geoPolygon));
                document.Add(new XYShapeField("xy", xyPolygon));
                writer.AddDocument(document);
                writer.Commit();
            }

            using var searchDirectory = new MMapDirectory(directoryPath);
            using var searcher = new IndexSearcher(searchDirectory, new IndexSearcherConfig { ParallelSearch = false });
            CancellationToken cancellationToken = TestContext.Current.CancellationToken;
            var matchAll = new MatchAllDocsQuery();

            Assert.Equal(1, searcher.Search(
                matchAll, 1, SortField.GeoDistance("location", new GeoPoint(0, 180))).TotalHits);
            Assert.Equal(1, searcher.Search(
                matchAll, 1, SortField.XYDistance("position", new XYPoint(0, 0))).TotalHits);

            foreach (SpatialRelation relation in Enum.GetValues<SpatialRelation>())
            {
                long expectedHits = relation == SpatialRelation.Disjoint ? 0 : 1;
                TopDocs geoRelation = searcher.Search(new GeoShapeQuery("geo", relation, geoPolygon), 1, cancellationToken);
                TopDocs xyRelation = searcher.Search(new XYShapeQuery("xy", relation, xyPolygon), 1, cancellationToken);
                Assert.Equal(expectedHits, geoRelation.TotalHits);
                Assert.Equal(expectedHits, xyRelation.TotalHits);
            }

            ISearchAggregationRequest[] requests =
            [
                new AggregationRequest("rank", "rank"),
                new GeoDistanceAggregationRequest("distance", "location", new GeoPoint(0, 180),
                    [new GeoDistanceRange(0, 20_000)]),
                new GeoCentroidAggregationRequest("centroid", "geo"),
                new GeoBoundsAggregationRequest("bounds", "geo"),
            ];
            var (results, aggregations) = searcher.SearchWithAggregations(
                matchAll, 1, requests, cancellationToken);
            Assert.Equal(1, results.TotalHits);
            Assert.Collection(
                aggregations,
                numeric => Assert.Equal("rank", numeric.Name),
                distance => Assert.Equal("distance", distance.Name),
                centroid => Assert.Equal("centroid", centroid.Name),
                bounds => Assert.Equal("bounds", bounds.Name));
            Assert.Equal(1, Assert.IsType<AggregationResult>(aggregations[0]).Count);
            Assert.Equal(1, Assert.IsType<GeoDistanceAggregationResult>(aggregations[1]).Buckets[0].DocumentCount);
            var centre = Assert.IsType<GeoCentroidAggregationResult>(aggregations[2]);
            Assert.Equal(1, centre.ContributingDocumentCount);
            Assert.InRange(centre.Centroid!.Value.Latitude, -0.001, 0.001);
            // The polygon lies over the date line, so its middle is at 180 degrees, east or west.
            Assert.InRange(Math.Abs(centre.Centroid.Value.Longitude), 179.999, 180);
            var box = Assert.IsType<GeoBoundsAggregationResult>(aggregations[3]);
            Assert.Equal(1, box.ContributingDocumentCount);
            Assert.True(box.Bounds!.Value.CrossesDateline);
            Assert.InRange(box.Bounds.Value.West, 169.999, 170.001);
            Assert.InRange(box.Bounds.Value.East, -170.001, -169.999);
        }
        finally
        {
            if (Directory.Exists(directoryPath))
                Directory.Delete(directoryPath, recursive: true);
        }
    }

    private static void Append(PackedBkdFieldBuffer buffer, float x, float y, int document)
    {
        byte[] packed = new byte[8];
        XYEncodingUtils.Encode(x, packed.AsSpan(0, 4));
        XYEncodingUtils.Encode(y, packed.AsSpan(4, 4));
        buffer.Append(packed, document);
    }

    private struct VisitAllVisitor : IPackedBkdIntersectVisitor
    {
        internal List<(int Document, float X, float Y)> Points { get; }

        public VisitAllVisitor()
        {
            Points = [];
        }

        public PackedBkdCellRelation Compare(ReadOnlySpan<byte> minimum, ReadOnlySpan<byte> maximum)
            => PackedBkdCellRelation.Crosses;

        public void Visit(int docId) => Assert.Fail("Every point has to come with its value.");

        public void Visit(int docId, ReadOnlySpan<byte> packedValue)
            => Points.Add((docId, XYEncodingUtils.Decode(packedValue), XYEncodingUtils.Decode(packedValue[4..])));
    }
}
