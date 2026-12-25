using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Searches shapes that reach most of the way round the world.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class WideGeoShapeTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly GeoRectangle Wide = new(-60, -170, 60, 170);

    [Theory(DisplayName = "Wide shapes: Every point of a wide rectangle is found")]
    [InlineData(false)]
    [InlineData(true)]
    public void PointsOfAWideRectangle_AreFound(bool swapped)
    {
        // The points around the edge of the world are outside the rectangle, and keep it from being answered in bulk.
        var points = new List<GeoPoint>();
        for (int longitude = -180; longitude < 180; longitude += 5)
            for (int latitude = -75; latitude <= 75; latitude += 5)
                points.Add(new GeoPoint(latitude, longitude));
        bool Inside(GeoPoint point) => Math.Abs(point.Longitude) <= 170 && Math.Abs(point.Latitude) <= 60;

        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            if (swapped)
            {
                var document = new LeanDocument();
                document.Add(new LatLonShapeField("geo", Wide));
                writer.AddDocument(document);
            }
            else
            {
                foreach (GeoPoint point in points)
                {
                    var document = new LeanDocument();
                    document.Add(new LatLonShapeField("geo", point));
                    writer.AddDocument(document);
                }
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        int[] Search(SpatialRelation relation, IGeoGeometry geometry)
            => [.. searcher.Search(new GeoShapeQuery("geo", relation, geometry), points.Count, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId).Order()];
        foreach (SpatialRelation relation in new[] { SpatialRelation.Intersects, swapped ? SpatialRelation.Contains : SpatialRelation.Within, SpatialRelation.Disjoint })
        {
            GeoPoint[] expected = [.. points.Where(point => Inside(point) == (relation != SpatialRelation.Disjoint))];
            GeoPoint[] actual = swapped
                ? [.. points.Where(point => Search(relation, point).Length == 1)]
                : [.. Search(relation, Wide).Select(id => points[id])];
            Assert.True(expected.SequenceEqual(actual), $"{relation}: missed {string.Join(" ", expected.Except(actual))}; extra {string.Join(" ", actual.Except(expected))}");
        }
    }
}
