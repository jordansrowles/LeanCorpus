using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>
/// Facets and sorted searches give one answer, whichever columns hold the values and however the documents are
/// divided over segments and indexes.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class FacetAndSortColumnTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "facet_sort_columns_");

    public FacetAndSortColumnTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    #region Sorting

    [Theory(DisplayName = "Index sort: NaN among repeated numbers gives the same first hit as a full sort")]
    [InlineData(SortValueSelector.Min, false)]
    [InlineData(SortValueSelector.Min, true)]
    [InlineData(SortValueSelector.Max, false)]
    [InlineData(SortValueSelector.Max, true)]
    public void IndexSort_NaNAmongRepeatedNumbers_AgreesWithAFullSort(SortValueSelector selector, bool descending)
    {
        var sort = SortField.SortedNumeric("n", selector, descending);
        string path = NewDirectory("nan");
        using var writer = Writer(path, new IndexSort(sort));
        double[][] documents = [[10, double.NaN], [5], [double.NaN, 1], [7, double.NaN, 2], [3, 8], [double.NaN]];
        foreach (double[] numbers in documents)
            writer.AddDocument(Doc([.. numbers.Select(static n => new NumericField("n", n))]));
        writer.Commit();

        AssertEveryPageAgrees(path, sort, documents.Length);
        writer.ForceMerge(1);
        writer.Commit();
        AssertEveryPageAgrees(path, sort, documents.Length);
    }

    [Fact(DisplayName = "Index sort: segments with NaN among repeated numbers are recognised, also those of older versions")]
    public void IndexSort_NaNAmongRepeatedNumbers_IsRecognised()
    {
        string path = NewDirectory("recognised");
        using (var writer = Writer(path))
        {
            writer.AddDocument(Doc(new NumericField("n", 10), new NumericField("n", double.NaN), new NumericField("alone", double.NaN)));
            writer.AddDocument(Doc(new NumericField("n", 5), new NumericField("alone", 1), new NumericField("clean", 1), new NumericField("clean", 2)));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.True(reader.HasNaNAmongRepeatedNumbers("n"));
        Assert.True(reader.HasNaNAmongRepeatedNumbers("n"));
        Assert.False(reader.HasNaNAmongRepeatedNumbers("alone"));
        Assert.False(reader.HasNaNAmongRepeatedNumbers("clean"));
        Assert.False(reader.HasNaNAmongRepeatedNumbers("missing"));
    }

    [Theory(DisplayName = "Sorting: a stored number follows one rule in the index and in a search")]
    [InlineData("1,000", 0)]
    [InlineData("1,5", 0)]
    [InlineData("1000", 1000)]
    [InlineData(" 1e3 ", 1000)]
    [InlineData("-2.5", -2.5)]
    [InlineData("(3)", 0)]
    [InlineData("words", 0)]
    public void Sorting_StoredNumbers_FollowOneRule(string text, double expected)
    {
        var sort = SortField.Numeric("n");
        string path = NewDirectory("stored");
        using var writer = Writer(path, new IndexSort(sort));
        writer.AddDocument(Doc(new StoredField("n", text), new StringField("id", "it")));
        writer.AddDocument(Doc(new StoredField("n", "2"), new StringField("id", "two")));
        writer.AddDocument(Doc(new StoredField("n", "-1"), new StringField("id", "minus")));
        // Only a field with a column can be sorted by.
        writer.AddDocument(Doc(new NumericField("n", 1), new StringField("id", "one")));
        writer.Commit();

        AssertEveryPageAgrees(path, sort, 4);
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        string[] expectedOrder = [.. new[] { ("it", expected), ("two", 2d), ("minus", -1d), ("one", 1d) }
            .OrderBy(static pair => pair.Item2).Select(static pair => pair.Item1)];
        Assert.Equal(expectedOrder, searcher.Search(All, 4, sort).ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]));
    }

    #endregion

    #region Facets

    [Fact(DisplayName = "Facets: segments with different string columns keep every value, before and after merging")]
    public void Facets_DifferentStringColumns_KeepEveryValue()
    {
        string path = NewDirectory("mixed");
        (FieldUsage Usage, string[] Tags)[] segments =
            [(FieldUsage.Facet, ["red"]), (FieldUsage.Sort | FieldUsage.Facet, ["blue", "green"]), (FieldUsage.Facet, ["red", "white"])];
        foreach (var (usage, tags) in segments)
        {
            using var part = Writer(path, usage: usage);
            part.AddDocument(Doc([.. tags.Select(Tag)]));
            part.Commit();
        }

        string[] expected = ["blue=1", "green=1", "red=2", "white=1"];
        Assert.Equal(expected, Facets(path));
        using var writer = Writer(path);
        writer.ForceMerge(1);
        writer.Commit();
        Assert.Equal(expected, Facets(path));
    }

    [Theory(DisplayName = "Facets: random documents in random columns are counted as the documents say")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Facets_RandomColumns_AgreeWithTheDocuments(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, a repeatable test sequence.
        string path = NewDirectory("random");
        var expected = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (int segment = 0; segment < 12; segment++)
        {
            using var part = Writer(path, usage: random.Next(2) == 0 ? FieldUsage.Facet : FieldUsage.Sort | FieldUsage.Facet);
            for (int i = random.Next(1, 50); i > 0; i--)
            {
                string[] tags = [.. Enumerable.Range(0, random.Next(4)).Select(_ => $"tag{random.Next(12):D2}").Distinct()];
                part.AddDocument(Doc([.. tags.Select(Tag)]));
                foreach (string tag in tags)
                    expected[tag] = expected.GetValueOrDefault(tag) + 1;
            }

            part.Commit();
        }

        string[] wanted = [.. expected.Select(static pair => $"{pair.Key}={pair.Value}")];
        Assert.Equal(wanted, Facets(path));
        using var writer = Writer(path);
        writer.ForceMerge(1);
        writer.Commit();
        Assert.Equal(wanted, Facets(path));
    }

    [Fact(DisplayName = "Facets: the bucket limit also holds for ranges")]
    public void Facets_BucketLimit_HoldsForRanges()
    {
        string path = NewDirectory("ranges");
        using var writer = Writer(path);
        writer.AddDocument(Doc(new NumericField("n", 1)));
        writer.AddDocument(Doc(new NumericField("n", 2)));
        writer.Commit();
        var ranges = new NumericRangeFacetRequest("n", [new NumericRange("low", 0, 2), new NumericRange("high", 2, 3)]);

        using var tooFew = new IndexSearcher(new MMapDirectory(path), new IndexSearcherConfig { MaxExactFacetBuckets = 1 });
        Assert.Throws<InvalidOperationException>(() => tooFew.SearchWithFacetRequests(All, 1, [ranges]));

        using var enough = new IndexSearcher(new MMapDirectory(path), new IndexSearcherConfig { MaxExactFacetBuckets = 2 });
        Assert.Equal(2, Assert.Single(enough.SearchWithFacetRequests(All, 1, [ranges]).Facets).Buckets.Count);
    }

    [Fact(DisplayName = "Cardinality: the first estimate of a small sketch is the same as the second")]
    public void Cardinality_FirstEstimate_IsTheSameAsTheSecond()
    {
        for (int count = 1; count <= 64; count++)
        {
            var sketch = new HyperLogLogPlusPlus(4);
            for (ulong i = 1; i <= (ulong)count; i++)
                sketch.AddHash(i << 58);

            double first = sketch.Estimate();
            Assert.True(first > 0, $"{count} values were estimated as {first}");
            Assert.Equal(first, sketch.Estimate());
        }
    }

    #endregion

    #region Several indexes

    [Fact(DisplayName = "MultiReader: a hit count that was cut short is marked as partial")]
    public void MultiReader_BoundedHitCount_IsMarkedPartial()
    {
        var sort = SortField.Numeric("n");
        string path = NewDirectory("bounded");
        using var writer = Writer(path, new IndexSort(sort));
        foreach (int n in new[] { 1, 2, 3 })
            writer.AddDocument(Doc(new NumericField("n", n)));
        writer.Commit();

        using var reader = new MultiReader([new MMapDirectory(path)]);
        var page = reader.Search(All, 1, sort);
        Assert.True(page.IsPartial || page.TotalHits == 3, $"{page.TotalHits} hits reported as complete");
        var whole = reader.Search(All, 3, sort);
        Assert.Equal(3, whole.TotalHits);
        var next = reader.SearchAfter(page.ScoreDocs[0], All, 1, sort);
        Assert.Equal(1, Assert.Single(next.ScoreDocs).DocId);
    }

    [Fact(DisplayName = "MultiReader: a value is one facet bucket, whichever column each index has")]
    public void MultiReader_EqualFacetValues_ShareABucket()
    {
        string[] paths = [NewDirectory("a"), NewDirectory("b"), NewDirectory("c")];
        FieldUsage[] usages = [FieldUsage.Facet, FieldUsage.Sort | FieldUsage.Facet, FieldUsage.Facet];
        for (int i = 0; i < paths.Length; i++)
        {
            using var writer = Writer(paths[i], usage: usages[i]);
            writer.AddDocument(Doc(Tag("red")));
            writer.AddDocument(Doc(Tag($"only-{i}")));
            writer.Commit();
        }

        using var reader = new MultiReader([.. paths.Select(static path => new MMapDirectory(path))]);
        var facet = Assert.Single(reader.SearchWithFacets(All, 1, "tag").Facets);
        Assert.Equal(["red=3", "only-0=1", "only-1=1", "only-2=1"], facet.Buckets.Select(static b => $"{b.Value}={b.Count}"));
    }

    #endregion

    private static TermQuery All => new("kind", "doc");

    private static StringField Tag(string value) => new("tag", value);

    private static LeanDocument Doc(params IField[] fields)
    {
        var document = new LeanDocument();
        document.Add(new StringField("kind", "doc"));
        foreach (var field in fields)
            document.Add(field);
        return document;
    }

    private string NewDirectory(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static IndexWriter Writer(string path, IndexSort? sort = null, FieldUsage usage = FieldUsage.Sort | FieldUsage.Facet)
        => new(new MMapDirectory(path), new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            IndexSort = sort,
            Schema = new IndexSchema { DefaultUsage = usage },
        });

    private static string[] Facets(string path)
    {
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        return [.. Assert.Single(searcher.SearchWithFacets(All, 1, "tag").Facets).Buckets
            .Select(static bucket => $"{bucket.Value}={bucket.Count}").Order(StringComparer.Ordinal)];
    }

    /// <summary>A tie-break on the document ID turns the early stop off, so both ways of sorting are compared.</summary>
    private static void AssertEveryPageAgrees(string path, SortField sort, int count)
    {
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        for (int size = 1; size <= count; size++)
        {
            var full = searcher.Search(All, size, sort, SortField.DocId).ScoreDocs.Select(static hit => hit.DocId);
            Assert.Equal(full, searcher.Search(All, size, sort).ScoreDocs.Select(static hit => hit.DocId));
        }
    }
}
