using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Verifies that field types beyond text/string/numeric (vectors, geo points,
/// sorted doc values) survive the concurrent indexing path. Previously DWPT
/// silently dropped these.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class ConcurrentFieldCoverageTests : IDisposable
{
    private readonly string _dir = RepositoryTemporaryStorage.NewPath("tests", "ll-cfc-");

    public ConcurrentFieldCoverageTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    /// <summary>
    /// Verifies the Add Documents Concurrent: Preserves Vectors scenario.
    /// </summary>
    [Fact(DisplayName = "Add Documents Concurrent: Preserves Vectors")]
    public void AddDocumentsConcurrent_PreservesVectors()
    {
        var directory = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MaxBufferedDocs = 500 }))
        {
            var docs = new List<LeanDocument>();
            for (int i = 0; i < 32; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new StringField("id", i.ToString()));
                var v = new float[] { i / 32f, 1f - i / 32f, 0.5f, 0.25f };
                doc.Add(new VectorField("emb", new ReadOnlyMemory<float>(v)));
                docs.Add(doc);
            }

            writer.AddDocumentsConcurrent(docs);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        AssertVectors(searcher, 32);
    }

    /// <summary>
    /// Verifies ordinary AddDocument preserves vectors through the configured DWPT pool.
    /// </summary>
    [Fact(DisplayName = "Add Document: Preserves Vectors Through DWPT Pool")]
    public void AddDocument_PreservesVectorsThroughDwptPool()
    {
        var directory = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, IndexingConcurrency = 4, MaxBufferedDocs = 100 }))
        {
            for (int i = 0; i < 64; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new StringField("id", i.ToString()));
                var v = new float[] { i / 64f, 1f - i / 64f, 0.5f, 0.25f };
                doc.Add(new VectorField("emb", new ReadOnlyMemory<float>(v)));
                writer.AddDocument(doc);
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        AssertVectors(searcher, 64);
    }

    /// <summary>
    /// Verifies the Add Documents Concurrent: Preserves Geo Points scenario.
    /// </summary>
    [Fact(DisplayName = "Add Documents Concurrent: Preserves Geo Points")]
    public void AddDocumentsConcurrent_PreservesGeoPoints()
    {
        var directory = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MaxBufferedDocs = 500 }))
        {
            var docs = new List<LeanDocument>
            {
                MakeCity("London", 51.5074, -0.1278),
                MakeCity("Paris", 48.8566, 2.3522),
                MakeCity("New York", 40.7128, -74.0060),
                MakeCity("Tokyo", 35.6762, 139.6503),
                MakeCity("Sydney", -33.8688, 151.2093),
            };

            writer.AddDocumentsConcurrent(docs);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var query = new GeoBoundingBoxQuery("location", 47.0, 53.0, -2.0, 4.0);
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        Assert.Equal(2, results.TotalHits);
        foreach (var (city, latitude, longitude) in new[]
                 {
                     ("London", 51.5074, -0.1278), ("Paris", 48.8566, 2.3522), ("New York", 40.7128, -74.0060),
                     ("Tokyo", 35.6762, 139.6503), ("Sydney", -33.8688, 151.2093)
                 })
        {
            var near = searcher.Search(new GeoBoundingBoxQuery("location", latitude - 0.01, latitude + 0.01, longitude - 0.01, longitude + 0.01), 10, TestContext.Current.CancellationToken);
            Assert.Equal(city, searcher.GetStoredFields(Assert.Single(near.ScoreDocs).DocId)["city"][0]);
        }
    }

    /// <summary>
    /// Verifies the Add Documents Concurrent: Populates Sorted Doc Values For String Fields scenario.
    /// </summary>
    [Fact(DisplayName = "Add Documents Concurrent: Populates Sorted Doc Values For String Fields")]
    public void AddDocumentsConcurrent_PopulatesSortedDocValuesForStringFields()
    {
        var directory = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MaxBufferedDocs = 500 }))
        {
            var docs = new List<LeanDocument>();
            for (int i = 0; i < 20; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new StringField("category", i % 2 == 0 ? "even" : "odd"));
                doc.Add(new TextField("body", $"row {i}"));
                docs.Add(doc);
            }

            writer.AddDocumentsConcurrent(docs);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        int seen = 0;
        foreach (var reader in searcher.GetSegmentReaders())
        {
            var values = reader.GetSortedDocValues("category");
            Assert.NotNull(values);
            for (int doc = 0; doc < reader.MaxDoc; doc++, seen++)
            {
                int row = int.Parse(reader.GetStoredFields(doc)["body"][0][4..], System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(row % 2 == 0 ? "even" : "odd", values[doc]);
            }
        }

        Assert.Equal(20, seen);
    }

    // Every document has the vector it was given, and the search ranks all of them.
    private static void AssertVectors(IndexSearcher searcher, int count)
    {
        var results = searcher.Search(new VectorQuery("emb", new float[] { 0f, 1f, 0.5f, 0.25f }, topK: count), count, TestContext.Current.CancellationToken);
        Assert.Equal(Enumerable.Range(0, count), results.ScoreDocs.Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], System.Globalization.CultureInfo.InvariantCulture)));

        int seen = 0;
        foreach (var reader in searcher.GetSegmentReaders())
        {
            for (int doc = 0; doc < reader.MaxDoc; doc++, seen++)
            {
                float share = int.Parse(reader.GetStoredFields(doc)["id"][0], System.Globalization.CultureInfo.InvariantCulture) / (float)count;
                float[] vector = [share, 1f - share, 0.5f, 0.25f];
                float length = MathF.Sqrt(vector.Sum(static part => part * part));
                Assert.All(reader.GetVector("emb", doc)!.Zip(vector), pair => Assert.Equal(pair.Second / length, pair.First, 5));
            }
        }
        Assert.Equal(count, seen);
    }

    private static LeanDocument MakeCity(string name, double lat, double lon)
    {
        var doc = new LeanDocument();
        doc.Add(new StringField("city", name));
        doc.Add(new GeoPointField("location", lat, lon));
        return doc;
    }
}
