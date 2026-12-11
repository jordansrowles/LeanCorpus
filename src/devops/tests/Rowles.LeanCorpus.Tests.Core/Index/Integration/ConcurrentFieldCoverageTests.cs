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
        var query = new VectorQuery("emb", new float[] { 0f, 1f, 0.5f, 0.25f }, topK: 5);
        var results = searcher.Search(query, 5, TestContext.Current.CancellationToken);

        Assert.True(results.TotalHits > 0, "Expected vector hits but the concurrent path dropped vectors.");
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
        var query = new VectorQuery("emb", new float[] { 0f, 1f, 0.5f, 0.25f }, topK: 5);
        var results = searcher.Search(query, 5, TestContext.Current.CancellationToken);

        Assert.True(results.TotalHits > 0);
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
        var values = new List<string>();
        foreach (var reader in searcher.GetSegmentReaders())
        {
            var segmentValues = reader.GetSortedDocValues("category");
            if (segmentValues is not null)
                values.AddRange(segmentValues.Where(static v => v is not null)!);
        }

        Assert.Equal(20, values.Count);
        Assert.All(values, v => Assert.Contains(v, new[] { "even", "odd" }));
    }

    private static LeanDocument MakeCity(string name, double lat, double lon)
    {
        var doc = new LeanDocument();
        doc.Add(new StringField("city", name));
        doc.Add(new GeoPointField("location", lat, lon));
        return doc;
    }
}
