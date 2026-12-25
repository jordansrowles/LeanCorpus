using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Equivalence suite: every field type indexed through the single-threaded path
/// must produce identical search results when indexed through the concurrent
/// (DWPT / AddDocumentsConcurrent) path.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class WriterEquivalenceTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "ll-equiv-");

    public WriterEquivalenceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_root);
    }

    [Fact(DisplayName = "Text field: both writer paths find the same documents")]
    public void TextField_BothPathsFindSameDocuments()
        => CheckBothPaths("text", BuildTextDocs(50), static searcher =>
            AssertMatches(searcher, new TermQuery("body", "fox"), Enumerable.Range(0, 17).Select(static n => n * 3)));

    [Fact(DisplayName = "String field: both writer paths find the same documents")]
    public void StringField_BothPathsFindSameDocuments()
        => CheckBothPaths("string", BuildStringDocs(40), static searcher =>
            AssertMatches(searcher, new TermQuery("category", "alpha"), Enumerable.Range(0, 20).Select(static n => n * 2)));

    [Fact(DisplayName = "Numeric field: both writer paths find the same documents")]
    public void NumericField_BothPathsFindSameDocuments()
        => CheckBothPaths("numeric", BuildNumericDocs(60), static searcher =>
            AssertMatches(searcher, new RangeQuery("price", 10, 30), Enumerable.Range(10, 21)));

    [Fact(DisplayName = "Vector field: both writer paths find every document and the same nearest one")]
    public void VectorField_BothPathsFindSameDocuments()
        => CheckBothPaths("vector", BuildVectorDocs(32), static searcher =>
        {
            // Each segment returns its own nearest documents, so ask for more than there are.
            var query = new VectorQuery("emb", new float[] { 0f, 1f, 0.5f, 0.25f }, topK: 200);
            AssertMatches(searcher, query, Enumerable.Range(0, 32));
            Assert.Equal(["00"], Ids(searcher, searcher.Search(query, 1)));
        });

    [Fact(DisplayName = "Geo field: both writer paths find the same cities")]
    public void GeoField_BothPathsFindSameDocuments()
        => CheckBothPaths("geo", BuildGeoDocs(), static searcher =>
            AssertMatches(searcher, new GeoBoundingBoxQuery("location", 47.0, 53.0, -2.0, 4.0), [0, 1]));

    [Fact(DisplayName = "Sorted column: both writer paths collapse to one document per category")]
    public void SortedDocValues_BothPathsCollapseToOneDocumentPerCategory()
        => CheckBothPaths("collapse", BuildCategoryDocs(30), static searcher =>
        {
            var results = searcher.SearchWithCollapse(new TermQuery("body", "item"), 200, new CollapseField("category"));
            Assert.Equal(3, results.TotalHits);
            Assert.Equal([0, 1, 2], Ids(searcher, results).Select(static id => int.Parse(id, CultureInfo.InvariantCulture) % 3).Order());
        });

    [Fact(DisplayName = "Mixed fields: both writer paths keep each field with its own document")]
    public void MixedFields_BothPathsKeepFieldsTogether()
        => CheckBothPaths("mixed", BuildMixedDocs(25), static searcher =>
        {
            var (results, facets) = searcher.SearchWithFacets(new TermQuery("body", "item"), 200, "category");
            Assert.Equal(25, results.TotalHits);
            Assert.Equal(
                ["alpha:13", "beta:12"],
                Assert.Single(facets).Buckets.Select(static b => $"{b.Value}:{b.Count}").Order(StringComparer.Ordinal));
            AssertMatches(
                searcher,
                new BooleanQuery.Builder()
                    .Add(new TermQuery("category", "beta"), Occur.Must)
                    .Add(new RangeQuery("price", 4, 9), Occur.Must)
                    .Build(),
                [5, 7, 9]);
        });

    #region Helpers

    /// <summary>Runs <paramref name="check"/> on an index written one document at a time, then on one written concurrently.</summary>
    private void CheckBothPaths(string name, List<LeanDocument> docs, Action<IndexSearcher> check)
    {
        foreach (var (path, index) in new[] { ("single", Sequential(docs)), ("concurrent", Concurrent(docs)) })
        {
            using var directory = new MMapDirectory(Directory.CreateDirectory(Path.Combine(_root, $"{name}-{path}")).FullName);
            using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MaxBufferedDocs = 8 }))
            {
                index(writer);
                writer.Commit();
            }

            using var searcher = new IndexSearcher(directory);
            Assert.Equal(docs.Count, searcher.Search(new MatchAllDocsQuery(), 1).TotalHits);
            check(searcher);
        }
    }

    private static void AssertMatches(IndexSearcher searcher, Query query, IEnumerable<int> expected)
    {
        var results = searcher.Search(query, 200);
        string[] names = Names(expected);
        Assert.Equal(names, Ids(searcher, results));
        Assert.Equal(names.Length, results.TotalHits);
    }

    private static string[] Ids(IndexSearcher searcher, TopDocs results) =>
        [.. results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).OrderBy(static id => id, StringComparer.Ordinal)];

    private static string[] Names(IEnumerable<int> numbers) =>
        [.. numbers.Select(static n => n.ToString("D2", CultureInfo.InvariantCulture))];

    private static LeanDocument NewDocument(int number)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", number.ToString("D2", CultureInfo.InvariantCulture), stored: true));
        return document;
    }

    private static Action<IndexWriter> Sequential(List<LeanDocument> docs) =>
        writer =>
        {
            foreach (var doc in docs)
                writer.AddDocument(doc);
        };

    private static Action<IndexWriter> Concurrent(List<LeanDocument> docs) =>
        writer => writer.AddDocumentsConcurrent(docs);

    private static List<LeanDocument> BuildTextDocs(int count)
    {
        var docs = new List<LeanDocument>(count);
        for (int i = 0; i < count; i++)
        {
            var d = NewDocument(i);
            d.Add(new TextField("body", i % 3 == 0 ? "the quick brown fox" : "lazy dog jumps"));
            docs.Add(d);
        }
        return docs;
    }

    private static List<LeanDocument> BuildStringDocs(int count)
    {
        var docs = new List<LeanDocument>(count);
        for (int i = 0; i < count; i++)
        {
            var d = NewDocument(i);
            d.Add(new StringField("category", i % 2 == 0 ? "alpha" : "beta"));
            docs.Add(d);
        }
        return docs;
    }

    private static List<LeanDocument> BuildNumericDocs(int count)
    {
        var docs = new List<LeanDocument>(count);
        for (int i = 0; i < count; i++)
        {
            var d = NewDocument(i);
            d.Add(new NumericField("price", i));
            docs.Add(d);
        }
        return docs;
    }

    private static List<LeanDocument> BuildVectorDocs(int count)
    {
        var docs = new List<LeanDocument>(count);
        for (int i = 0; i < count; i++)
        {
            var d = NewDocument(i);
            var v = new float[] { i / (float)count, 1f - i / (float)count, 0.5f, 0.25f };
            d.Add(new VectorField("emb", new ReadOnlyMemory<float>(v)));
            docs.Add(d);
        }
        return docs;
    }

    private static List<LeanDocument> BuildGeoDocs()
    {
        var cities = new[]
        {
            ("London",   51.5074,  -0.1278),
            ("Paris",    48.8566,   2.3522),
            ("New York", 40.7128, -74.0060),
            ("Tokyo",    35.6762, 139.6503),
            ("Sydney",  -33.8688, 151.2093),
        };
        var docs = new List<LeanDocument>();
        for (int i = 0; i < cities.Length; i++)
        {
            var (name, lat, lon) = cities[i];
            var d = NewDocument(i);
            d.Add(new StringField("city", name));
            d.Add(new GeoPointField("location", lat, lon));
            docs.Add(d);
        }
        return docs;
    }

    private static List<LeanDocument> BuildCategoryDocs(int count)
    {
        var cats = new[] { "alpha", "beta", "gamma" };
        var docs = new List<LeanDocument>(count);
        for (int i = 0; i < count; i++)
        {
            var d = NewDocument(i);
            d.Add(new TextField("body", "item"));
            d.Add(new StringField("category", cats[i % cats.Length]));
            docs.Add(d);
        }
        return docs;
    }

    private static List<LeanDocument> BuildMixedDocs(int count)
    {
        var cats = new[] { "alpha", "beta" };
        var docs = new List<LeanDocument>(count);
        for (int i = 0; i < count; i++)
        {
            var d = NewDocument(i);
            d.Add(new TextField("body", "item"));
            d.Add(new StringField("category", cats[i % cats.Length]));
            d.Add(new NumericField("price", i));
            docs.Add(d);
        }
        return docs;
    }

    #endregion
}
