using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Contains unit tests for Collapsing.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public class CollapsingTests : IDisposable
{
    private readonly string _dir;

    public CollapsingTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "collapse_tests_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
        catch { /* mmap handles may linger on Windows */ }
    }

    private void IndexArticles()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });

        // Multiple articles per category
        AddArticle(writer, "Cat Care 101", "pets", 0.9f);
        AddArticle(writer, "Dog Training Guide", "pets", 0.8f);
        AddArticle(writer, "Fish Tank Setup", "pets", 0.5f);
        AddArticle(writer, "C# Basics", "tech", 0.95f);
        AddArticle(writer, "Python Tips", "tech", 0.7f);
        AddArticle(writer, "Pasta Recipes", "food", 0.85f);
        AddArticle(writer, "Bread Baking", "food", 0.6f);

        writer.Commit();
    }

    private static void AddArticle(IndexWriter writer, string title, string category, float relevance)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("title", title));
        doc.Add(new StringField("category", category));
        doc.Add(new NumericField("relevance", relevance));
        writer.AddDocument(doc);
    }

    /// <summary>
    /// Verifies the Collapse: Groups By Field Returns One Per Group scenario.
    /// </summary>
    [Fact(DisplayName = "Collapse: Groups By Field Returns One Per Group")]
    public void Collapse_GroupsByField_ReturnsOnePerGroup()
    {
        IndexArticles();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        // Search all docs, collapse by category
        var results = searcher.SearchWithCollapse(
            new PrefixQuery("title", ""), 10,
            new CollapseField("category"));

        Assert.Equal(3, results.TotalHits);
        Assert.Equal(["food", "pets", "tech"], results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["category"][0]).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Verifies the Collapse: Top Score Keeps Best Per Group scenario.
    /// </summary>
    [Fact(DisplayName = "Collapse: Top Score Keeps Best Per Group")]
    public void Collapse_TopScore_KeepsBestPerGroup()
    {
        // The more often the word stands in a title of the same length, the higher the score.
        string[] titles = ["cat dog dog dog", "cat cat cat dog", "cat cat dog dog", "cat cat dog dog", "cat dog dog dog", "cat cat cat cat", "dog dog dog dog"];
        string[] categories = ["pets", "pets", "pets", "tech", "tech", "food", "none"];
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            for (int i = 0; i < titles.Length; i++)
                AddArticle(writer, titles[i], categories[i], 1f);
            writer.Commit();
        }
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var query = new TermQuery("title", "cat");
        ScoreDoc[] all = searcher.Search(query, 10, TestContext.Current.CancellationToken).ScoreDocs;

        var results = searcher.SearchWithCollapse(query, 10, new CollapseField("category", CollapseMode.TopScore));

        Assert.Equal([5, 1, 3], results.ScoreDocs.Select(static hit => hit.DocId));
        Assert.All(results.ScoreDocs, hit => Assert.Equal(all.Single(other => other.DocId == hit.DocId).Score, hit.Score));
    }

    /// <summary>
    /// Verifies the Collapse: Respects Top N scenario.
    /// </summary>
    [Fact(DisplayName = "Collapse: Respects Top N")]
    public void Collapse_RespectsTopN()
    {
        IndexArticles();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var results = searcher.SearchWithCollapse(
            new PrefixQuery("title", ""), 2,
            new CollapseField("category"));

        Assert.True(results.ScoreDocs.Length <= 2);
    }

    /// <summary>
    /// Verifies the Collapse: No Matches Returns Empty scenario.
    /// </summary>
    [Fact(DisplayName = "Collapse: No Matches Returns Empty")]
    public void Collapse_NoMatches_ReturnsEmpty()
    {
        IndexArticles();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var results = searcher.SearchWithCollapse(
            new TermQuery("title", "nonexistent"), 10,
            new CollapseField("category"));

        Assert.Equal(0, results.TotalHits);
    }

    /// <summary>
    /// Verifies the Collapse: Single Group Field Returns Single Result scenario.
    /// </summary>
    [Fact(DisplayName = "Collapse: Single Group Field Returns Single Result")]
    public void Collapse_SingleGroupField_ReturnsSingleResult()
    {
        // Index docs all with same category
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });
        for (int i = 0; i < 5; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"document number {i}"));
            doc.Add(new StringField("group", "same"));
            writer.AddDocument(doc);
        }
        writer.Commit();
        writer.Dispose();

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var results = searcher.SearchWithCollapse(
            new PrefixQuery("body", "document"), 10,
            new CollapseField("group"));

        // All in same group → single result
        Assert.Single(results.ScoreDocs);
    }

    /// <summary>
    /// Verifies collapse uses the minimum sorted-set value when single-valued DocValues are absent.
    /// </summary>
    [Fact(DisplayName = "Collapse: Multi Valued Field Uses Minimum Value")]
    public void Collapse_MultiValuedField_UsesMinimumValue()
    {
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var doc1 = new LeanDocument();
            doc1.Add(new TextField("body", "common"));
            doc1.Add(new StringField("group", "alpha"));
            doc1.Add(new StringField("group", "zed"));
            writer.AddDocument(doc1);

            var doc2 = new LeanDocument();
            doc2.Add(new TextField("body", "common"));
            doc2.Add(new StringField("group", "beta"));
            writer.AddDocument(doc2);

            var doc3 = new LeanDocument();
            doc3.Add(new TextField("body", "common"));
            doc3.Add(new StringField("group", "zed"));
            writer.AddDocument(doc3);
            writer.Commit();
        }

        Foundation.OldIndexFormat.RemoveFileRecords(_dir);
        foreach (var pathToDelete in Directory.GetFiles(_dir, "seg_*.dvs"))
            File.Delete(pathToDelete);

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var results = searcher.SearchWithCollapse(
            new TermQuery("body", "common"),
            10,
            new CollapseField("group"));

        Assert.Equal(3, results.TotalHits);
    }
}
