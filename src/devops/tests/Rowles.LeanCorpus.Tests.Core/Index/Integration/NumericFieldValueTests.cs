using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// A document that indexes a numeric field without doc values reads as missing, not as zero, when other
/// documents in the same segment store doc values for that field. Checked after a flush and after a merge.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class NumericFieldValueTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory(DisplayName = "A document without a numeric field's doc values is missing from its aggregation, not counted as zero")]
    [InlineData(false)]
    [InlineData(true)]
    public void NumericFieldWithoutDocValues_IsMissingNotZero(bool merged)
    {
        string path = NewPath();
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(Document("alpha", new NumericField("price", 5, stored: false, boost: 1f, storeDocValues: false)));
            writer.AddDocument(Document("beta", new NumericField("price", 10)));
            Finish(writer, merged);
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var (_, aggregations) = searcher.SearchWithAggregations(new TermQuery("body", "item"), 10, new AggregationRequest("price", "price"));
        AggregationResult stats = Assert.Single(aggregations);
        Assert.Equal(1, stats.Count);
        Assert.Equal(10, stats.Min);
        Assert.Equal(1, searcher.Search(new RangeQuery("price", 4, 6), 10).TotalHits);
    }

    [Theory(DisplayName = "A document without a 64-bit integer field's doc values is missing from its aggregation, not counted as zero")]
    [InlineData(false)]
    [InlineData(true)]
    public void Int64FieldWithoutDocValues_IsMissingNotZero(bool merged)
    {
        string path = NewPath();
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(Document("alpha", new Int64Field("tick", 5, stored: false, boost: 1f, storeDocValues: false)));
            writer.AddDocument(Document("beta", new Int64Field("tick", 10)));
            Finish(writer, merged);
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var (_, aggregations) = searcher.SearchWithAggregations(new TermQuery("body", "item"), 10, new AggregationRequest("tick", "tick"));
        AggregationResult stats = Assert.Single(aggregations);
        Assert.Equal(1, stats.Count);
        Assert.Equal(10, stats.Min);
        Assert.Equal(1, searcher.Search(new Int64RangeQuery("tick", 4, 6), 10).TotalHits);
    }

    [Theory(DisplayName = "A function score leaves a document without the field's doc values unchanged, not multiplied by zero")]
    [InlineData(false)]
    [InlineData(true)]
    public void FunctionScore_DocumentWithoutDocValues_KeepsItsScore(bool merged)
    {
        string path = NewPath();
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(Document("alpha", new NumericField("price", 5, stored: false, boost: 1f, storeDocValues: false)));
            writer.AddDocument(Document("beta", new NumericField("price", 10)));
            writer.AddDocument(Document("gamma"));
            Finish(writer, merged);
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        foreach (string id in new[] { "gamma", "alpha" })
        {
            var hits = searcher.Search(new FunctionScoreQuery(new TermQuery("body", id), "price"), 10);
            var hit = Assert.Single(hits.ScoreDocs);
            Assert.Equal(id, searcher.GetStoredFields(hit.DocId)["id"][0]);
            Assert.True(hit.Score > 0, $"Document '{id}' has no doc values for 'price' but scored {hit.Score}.");
        }
    }

    #region Helpers

    /// <summary>Commits, and when <paramref name="merged"/> adds a second segment and merges the two.</summary>
    private static void Finish(IndexWriter writer, bool merged)
    {
        writer.Commit();
        if (!merged)
            return;
        writer.AddDocument(Document("other"));
        writer.Commit();
        writer.ForceMerge(1);
        writer.Commit();
    }

    private static LeanDocument Document(string id, params IField[] fields)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new TextField("body", $"item {id}"));
        foreach (var field in fields)
            document.Add(field);
        return document;
    }

    private string NewPath()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    #endregion
}
