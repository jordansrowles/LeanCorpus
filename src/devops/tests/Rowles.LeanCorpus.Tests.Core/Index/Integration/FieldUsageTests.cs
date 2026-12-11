using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Field usages decide which sort and facet structures the writer builds, are recorded per segment and per
/// commit, and are enforced by the searcher.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class FieldUsageTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "field-usage-");

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_root);

    #region Structures

    [Fact(DisplayName = "Field usage: undeclared fields build no sort or facet structures")]
    public void UndeclaredFields_BuildNoSortOrFacetStructures()
    {
        string path = Write(nameof(UndeclaredFields_BuildNoSortOrFacetStructures), schema: null);

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.False(reader.HasSortedDocValues("tag"));
        Assert.False(reader.HasSortedSetDocValues("tag"));
        Assert.False(reader.HasBinaryDocValues("tag"));
        Assert.False(reader.HasNumericDocValues("price"));
        Assert.False(reader.HasSortedNumericDocValues("price"));
        Assert.False(reader.HasBinaryDocValues("note"));
        Assert.Equal(FieldUsage.None, reader.Info.FieldUsages!["tag"]);
        Assert.Equal(FieldUsage.None, reader.Info.FieldUsages["price"]);
        Assert.Equal(FieldUsage.None, reader.Info.FieldUsages["note"]);

        // Matching and range queries do not need any usage.
        Assert.Equal(1, searcher.Search(new TermQuery("tag", "red"), 10).TotalHits);
        Assert.Equal(2, searcher.Search(new RangeQuery("price", 1, 2), 10).TotalHits);
    }

    [Fact(DisplayName = "Field usage: each usage builds only its own structure")]
    public void EachUsage_BuildsOnlyItsOwnStructure()
    {
        var schema = new IndexSchema();
        schema.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Sort });
        schema.Add(new FieldMapping("colour", FieldType.String) { Usage = FieldUsage.Facet });
        schema.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.Facet });
        string path = Write(nameof(EachUsage_BuildsOnlyItsOwnStructure), schema);

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.True(reader.HasSortedDocValues("tag"));
        Assert.False(reader.HasSortedSetDocValues("tag"));
        Assert.False(reader.HasSortedDocValues("colour"));
        Assert.True(reader.HasSortedSetDocValues("colour"));
        Assert.True(reader.HasNumericDocValues("price"));
        Assert.Equal(FieldUsage.Sort, reader.Info.FieldUsages!["tag"]);
        Assert.Equal(FieldUsage.Facet, reader.Info.FieldUsages["colour"]);
    }

    [Fact(DisplayName = "Field usage: an index sort field is sortable without a declaration")]
    public void IndexSortField_IsSortableWithoutDeclaration()
    {
        string path = Write(nameof(IndexSortField_IsSortableWithoutDeclaration), schema: null,
            indexSort: new IndexSort(SortField.Numeric("price")));

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(FieldUsage.Sort, reader.Info.FieldUsages!["price"]);
        TopDocs sorted = searcher.Search(new MatchAllDocsQuery(), 10, SortField.Numeric("price", descending: true));
        Assert.Equal(["2", "3", "1"], StoredIds(searcher, sorted));
    }

    #endregion

    #region Enforcement

    [Fact(DisplayName = "Field usage: sort, facet, collapse and aggregate refuse undeclared fields")]
    public void UndeclaredFields_AreRefusedByEveryConsumer()
    {
        string path = Write(nameof(UndeclaredFields_AreRefusedByEveryConsumer), schema: null);
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var all = new MatchAllDocsQuery();

        var sort = Assert.Throws<FieldUsageException>(() => searcher.Search(all, 10, SortField.String("tag")));
        Assert.Equal("tag", sort.Field);
        Assert.Equal(FieldUsage.Sort, sort.RequiredUsage);
        Assert.Equal(FieldUsage.None, sort.WrittenUsage);
        Assert.Contains("IndexWriterConfig.Schema", sort.Message, StringComparison.Ordinal);

        var facet = Assert.Throws<FieldUsageException>(() => searcher.SearchWithFacets(all, 10, "tag"));
        Assert.Equal(FieldUsage.Facet, facet.RequiredUsage);
        Assert.Throws<FieldUsageException>(() => searcher.SearchWithCollapse(all, 10, new CollapseField("tag")));
        Assert.Throws<FieldUsageException>(() => searcher.SearchWithAggregations(all, 10,
            new AggregationRequest("prices", "price")));
    }

    [Fact(DisplayName = "Field usage: a field absent from every segment is not refused")]
    public void AbsentField_IsNotRefused()
    {
        string path = Write(nameof(AbsentField_IsNotRefused), schema: null);
        using var searcher = new IndexSearcher(new MMapDirectory(path));

        TopDocs sorted = searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("missing"));
        Assert.Equal(3, sorted.TotalHits);
        var (_, facets) = searcher.SearchWithFacets(new MatchAllDocsQuery(), 10, "missing");
        Assert.All(facets, facet => Assert.Empty(facet.Buckets));
    }

    [Fact(DisplayName = "Field usage: declared fields sort, facet, collapse and aggregate")]
    public void DeclaredFields_ServeEveryConsumer()
    {
        var schema = new IndexSchema();
        schema.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Sort | FieldUsage.Facet });
        schema.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.Sort });
        string path = Write(nameof(DeclaredFields_ServeEveryConsumer), schema);
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var all = new MatchAllDocsQuery();

        Assert.Equal(["1", "3", "2"], StoredIds(searcher, searcher.Search(all, 10, SortField.String("tag"))));
        var (_, facets) = searcher.SearchWithFacets(all, 10, "tag");
        Assert.Equal(3, Assert.Single(facets).Buckets.Count);
        Assert.Equal(3, searcher.SearchWithCollapse(all, 10, new CollapseField("tag")).ScoreDocs.Length);
        var (_, aggregations) = searcher.SearchWithAggregations(all, 10, new AggregationRequest("prices", "price"));
        Assert.Equal(3, Assert.Single(aggregations).Count);
    }

    #endregion

    #region Persistence

    [Fact(DisplayName = "Field usage: a writer reopened without a schema keeps the committed usages")]
    public void ReopenedWriter_KeepsCommittedUsages()
    {
        var schema = new IndexSchema();
        schema.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Sort });
        string path = Write(nameof(ReopenedWriter_KeepsCommittedUsages), schema);

        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(Document("4", "amber", 4));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(2, searcher.GetSegmentReaders().Count);
        Assert.All(searcher.GetSegmentReaders(),
            reader => Assert.Equal(FieldUsage.Sort, reader.Info.FieldUsages!["tag"]));
        Assert.Equal(["4", "1", "3", "2"],
            StoredIds(searcher, searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("tag"))));
    }

    [Fact(DisplayName = "Field usage: a merge keeps only the usages every input segment had")]
    public void Merge_KeepsTheIntersectionOfInputUsages()
    {
        var sortable = new IndexSchema();
        sortable.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Sort | FieldUsage.Facet });
        string path = Write(nameof(Merge_KeepsTheIntersectionOfInputUsages), sortable);

        var facetOnly = new IndexSchema();
        facetOnly.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Facet });
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { Schema = facetOnly }))
        {
            writer.AddDocument(Document("4", "amber", 4));
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(FieldUsage.Facet, reader.Info.FieldUsages!["tag"]);
        var (_, facets) = searcher.SearchWithFacets(new MatchAllDocsQuery(), 10, "tag");
        Assert.Equal(4, Assert.Single(facets).Buckets.Count);
        Assert.Throws<FieldUsageException>(() =>
            searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("tag")));
    }

    #endregion

    #region Schema

    [Fact(DisplayName = "Field usage: a stored display copy is accepted under a stored mapping")]
    public void StoredDisplayCopy_IsAcceptedUnderStoredMapping()
    {
        var schema = new IndexSchema { StrictMode = true };
        schema.Add(new FieldMapping("id", FieldType.String) { IsStored = true });
        schema.Add(new FieldMapping("title", FieldType.Text) { IsStored = true });
        string dir = Path.Combine(_root, nameof(StoredDisplayCopy_IsAcceptedUnderStoredMapping));
        Directory.CreateDirectory(dir);

        using var writer = new IndexWriter(new MMapDirectory(dir), new IndexWriterConfig { Schema = schema });
        var document = new LeanDocument();
        document.Add(new StringField("id", "1"));
        document.Add(new TextField("title", "Alpha", stored: false));
        document.Add(new StoredField("title", "Alpha (display)"));
        writer.AddDocument(document);
        writer.Commit();
    }

    [Fact(DisplayName = "Field usage: unknown usage bits are rejected")]
    public void UnknownUsageBits_AreRejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FieldMapping("tag", FieldType.String) { Usage = (FieldUsage)8 });

    #endregion

    #region Helpers

    private string Write(string name, IndexSchema? schema, IndexSort? indexSort = null)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var config = new IndexWriterConfig { IndexSort = indexSort };
        if (schema is not null)
            config.Schema = schema;
        using var writer = new IndexWriter(new MMapDirectory(dir), config);
        writer.AddDocument(Document("1", "blue", 1));
        writer.AddDocument(Document("2", "red", 3));
        writer.AddDocument(Document("3", "green", 2));
        writer.Commit();
        return dir;
    }

    private static LeanDocument Document(string id, string tag, double price)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new StringField("tag", tag, stored: false));
        document.Add(new StringField("colour", tag, stored: false));
        document.Add(new NumericField("price", price, stored: false));
        document.Add(new StoredField("note", $"note-{id}"));
        return document;
    }

    private static string[] StoredIds(IndexSearcher searcher, TopDocs results)
        => results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).ToArray();

    #endregion
}
