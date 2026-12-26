using System.Text.Json;
using System.Text.Json.Nodes;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Contains unit tests for Index Sort.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexSortTests : IClassFixture<TestDirectoryFixture>
{
    private readonly string _path;

    public IndexSortTests(TestDirectoryFixture fixture) => _path = fixture.Path;

    /// <summary>
    /// Verifies the Numeric Sort: Documents Returned In Sorted Order scenario.
    /// </summary>
    [Fact(DisplayName = "Numeric Sort: Documents Returned In Sorted Order")]
    public void NumericSort_DocumentsReturnedInSortedOrder()
    {
        var dir = Path.Combine(_path, nameof(NumericSort_DocumentsReturnedInSortedOrder));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        var config = new IndexWriterConfig
        {
            IndexSort = new IndexSort(SortField.Numeric("price"))
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            AddDocWithPrice(writer, "expensive", 30.0);
            AddDocWithPrice(writer, "cheap", 10.0);
            AddDocWithPrice(writer, "mid", 20.0);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(new WildcardQuery("title", "*"), 10, SortField.Numeric("price"));

        Assert.Equal(3, results.TotalHits);

        var prices = GetStoredDoubles(searcher, results, "price");
        Assert.Equal([10.0, 20.0, 30.0], prices);
        Assert.Equal(["10", "20", "30"], OnDisk(searcher, "price"));
    }

    /// <summary>
    /// Verifies the String Sort: Documents Returned In Sorted Order scenario.
    /// </summary>
    [Fact(DisplayName = "String Sort: Documents Returned In Sorted Order")]
    public void StringSort_DocumentsReturnedInSortedOrder()
    {
        var dir = Path.Combine(_path, nameof(StringSort_DocumentsReturnedInSortedOrder));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        var config = new IndexWriterConfig
        {
            IndexSort = new IndexSort(SortField.String("category"))
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            AddDocWithCategory(writer, "cherry", "fruit");
            AddDocWithCategory(writer, "almond", "nut");
            AddDocWithCategory(writer, "banana", "fruit");
            AddDocWithCategory(writer, "cashew", "nut");
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(new WildcardQuery("name", "*"), 10, SortField.String("category"));

        Assert.Equal(4, results.TotalHits);

        var categories = GetStoredStrings(searcher, results, "category");
        Assert.Equal(["fruit", "fruit", "nut", "nut"], categories);
        Assert.Equal(["fruit", "fruit", "nut", "nut"], OnDisk(searcher, "category"));
    }

    /// <summary>
    /// Verifies the Descending Sort: Documents Returned In Reverse Order scenario.
    /// </summary>
    [Fact(DisplayName = "Descending Sort: Documents Returned In Reverse Order")]
    public void DescendingSort_DocumentsReturnedInReverseOrder()
    {
        var dir = Path.Combine(_path, nameof(DescendingSort_DocumentsReturnedInReverseOrder));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        var config = new IndexWriterConfig
        {
            IndexSort = new IndexSort(SortField.Numeric("price", descending: true))
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            AddDocWithPrice(writer, "cheap", 10.0);
            AddDocWithPrice(writer, "expensive", 50.0);
            AddDocWithPrice(writer, "mid", 25.0);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(
            new WildcardQuery("title", "*"), 10,
            SortField.Numeric("price", descending: true));

        var prices = GetStoredDoubles(searcher, results, "price");
        Assert.Equal([50.0, 25.0, 10.0], prices);
        Assert.Equal(["50", "25", "10"], OnDisk(searcher, "price"));
    }

    /// <summary>
    /// Verifies the Index Sort: Segment Info Persists Sort Metadata scenario.
    /// </summary>
    [Fact(DisplayName = "Index Sort: Segment Info Persists Sort Metadata")]
    public void IndexSort_SegmentInfoPersistsSortMetadata()
    {
        var dir = Path.Combine(_path, nameof(IndexSort_SegmentInfoPersistsSortMetadata));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        var config = new IndexWriterConfig
        {
            IndexSort = new IndexSort(SortField.Numeric("price"))
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            AddDocWithPrice(writer, "item", 10.0);
            writer.Commit();
        }

        var segFiles = Directory.GetFiles(dir, "*.seg");
        Assert.NotEmpty(segFiles);
        var segInfo = Rowles.LeanCorpus.Index.Segment.SegmentInfo.ReadFrom(segFiles[0]);
        Assert.NotNull(segInfo.IndexSortFields);
        Assert.Single(segInfo.IndexSortFields);
        Assert.Equal("Numeric:price:False", segInfo.IndexSortFields[0]);
    }

    [Theory(DisplayName = "Index Sort: Round Trips Colon-Containing Field Names")]
    [InlineData("price:net")]
    [InlineData("price:True")]
    [InlineData("price:False")]
    [InlineData("price:Min")]
    [InlineData("price:Max")]
    [InlineData(":leading")]
    [InlineData("trailing:")]
    [InlineData("double::colon")]
    [InlineData(":")]
    public void IndexSort_RoundTripsColonContainingFieldNames(string fieldName)
    {
        foreach (bool descending in new[] { false, true })
        foreach (SortValueSelector selector in Enum.GetValues<SortValueSelector>())
        {
            var expected = new SortField(SortFieldType.Numeric, fieldName, descending, selector);
            var indexSort = new IndexSort(expected);
            string serialised = Assert.Single(indexSort.SerialisedFields);

            Assert.True(IndexSort.TryParseSerialisedField(serialised, out SortField parsed));
            Assert.Equal(expected.Type, parsed.Type);
            Assert.Equal(expected.FieldName, parsed.FieldName);
            Assert.Equal(expected.Descending, parsed.Descending);
            Assert.Equal(expected.Selector, parsed.Selector);
        }
    }

    [Fact(DisplayName = "Index Sort: Rejects Unsupported Fields")]
    public void IndexSort_RejectsUnsupportedFields()
    {
        Assert.Throws<ArgumentException>(
            () => new IndexSort(new SortField((SortFieldType)127, "price")));
    }

    /// <summary>
    /// Verifies the Index Sort: Early Termination Matches Sort Order scenario.
    /// </summary>
    [Fact(DisplayName = "Index Sort: Early Termination Matches Sort Order")]
    public void IndexSort_EarlyTermination_MatchesSortOrder()
    {
        var dir = Path.Combine(_path, nameof(IndexSort_EarlyTermination_MatchesSortOrder));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        var config = new IndexWriterConfig
        {
            IndexSort = new IndexSort(SortField.Numeric("price"))
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            for (int i = 100; i >= 1; i--)
                AddDocWithPrice(writer, $"item {i}", i);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(new TermQuery("title", "item"), 5, SortField.Numeric("price"));

        Assert.Equal(5, results.TotalHits);
        Assert.True(results.IsPartial);
        var prices = GetStoredDoubles(searcher, results, "price");
        Assert.Equal([1.0, 2.0, 3.0, 4.0, 5.0], prices);
        // It stopped after the first five documents. A search that reads all of them counts them.
        Assert.Equal([0, 1, 2, 3, 4], results.ScoreDocs.Select(static hit => hit.DocId));
        var all = searcher.Search(new TermQuery("title", "item"), 5, SortField.String("title"));
        Assert.Equal((100, false), (all.TotalHits, all.IsPartial));
    }

    /// <summary>
    /// Verifies early termination merges the best candidates from every sorted segment.
    /// </summary>
    [Fact(DisplayName = "Index Sort: Early Termination Merges Multiple Segments")]
    public void IndexSort_EarlyTermination_MergesMultipleSegments()
    {
        var dir = Path.Combine(_path, nameof(IndexSort_EarlyTermination_MergesMultipleSegments));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        var config = new IndexWriterConfig
        {
            IndexSort = new IndexSort(SortField.Numeric("price")),
            MaxBufferedDocs = 2,
            MergePolicy = NoMergePolicy.Instance
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            AddDocWithPrice(writer, "item", 100.0);
            AddDocWithPrice(writer, "item", 200.0);
            AddDocWithPrice(writer, "item", 1.0);
            AddDocWithPrice(writer, "item", 2.0);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(new TermQuery("title", "item"), 3, SortField.Numeric("price"));

        Assert.True(results.IsPartial);
        Assert.Equal([1.0, 2.0, 100.0], GetStoredDoubles(searcher, results, "price"));
    }

    [Fact(DisplayName = "Index Sort: Legacy Descending DocId Metadata Does Not Enable Early Termination")]
    public void IndexSort_LegacyDescendingDocIdMetadataDoesNotEnableEarlyTermination()
    {
        var dir = Path.Combine(_path, nameof(IndexSort_LegacyDescendingDocIdMetadataDoesNotEnableEarlyTermination));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig
        {
            MaxBufferedDocs = 100,
            MergeThreshold = 100,
        }))
        {
            for (int i = 0; i < 6; i++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("title", "item"));
                document.Add(new StoredField("id", $"doc-{i}"));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        string[] segmentPaths = Directory.GetFiles(dir, "seg_*.seg");
        Assert.Single(segmentPaths);
        foreach (string segmentPath in segmentPaths)
            SetLegacySortMetadata(segmentPath, "DocId::True");

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(
            new TermQuery("title", "item"),
            1,
            new SortField(SortFieldType.DocId, string.Empty, descending: true));

        Assert.False(results.IsPartial);
        Assert.Equal(6, results.TotalHits);
        Assert.Equal("doc-5", searcher.GetStoredFields(results.ScoreDocs[0].DocId)["id"][0]);
    }

    /// <summary>
    /// Verifies the Int64 index sort is physically applied before early termination.
    /// </summary>
    [Fact(DisplayName = "Index Sort: Int64 Early Termination Matches Sort Order")]
    public void IndexSort_Int64EarlyTermination_MatchesSortOrder()
    {
        var dir = Path.Combine(_path, nameof(IndexSort_Int64EarlyTermination_MatchesSortOrder));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        var config = new IndexWriterConfig
        {
            IndexSort = new IndexSort(SortField.Int64("ordinal"))
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            for (long ordinal = 100; ordinal >= 1; ordinal--)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("title", "item"));
                doc.Add(new Int64Field("ordinal", ordinal));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(new TermQuery("title", "item"), 5, SortField.Int64("ordinal"));

        Assert.Equal(5, results.TotalHits);
        Assert.True(results.IsPartial);
        var ordinals = results.ScoreDocs
            .Select(scoreDoc => long.Parse(
                searcher.GetStoredFields(scoreDoc.DocId)["ordinal"][0],
                System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal([1L, 2L, 3L, 4L, 5L], ordinals);
        // It stopped after the first five documents. A search that reads all of them counts them.
        Assert.Equal([0, 1, 2, 3, 4], results.ScoreDocs.Select(static hit => hit.DocId));
        var all = searcher.Search(new TermQuery("title", "item"), 5, SortField.String("title"));
        Assert.Equal((100, false), (all.TotalHits, all.IsPartial));
    }

    /// <summary>
    /// Verifies a non-default multi-valued selector survives segment metadata and early termination.
    /// </summary>
    [Fact(DisplayName = "Index Sort: Sorted Numeric Max Selector Matches Sort Order")]
    public void IndexSort_SortedNumericMaxSelector_MatchesSortOrder()
    {
        var dir = Path.Combine(_path, nameof(IndexSort_SortedNumericMaxSelector_MatchesSortOrder));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        var config = new IndexWriterConfig
        {
            IndexSort = new IndexSort(SortField.SortedNumeric("rank", SortValueSelector.Max))
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            AddDocWithRanks(writer, "a", 50, 1);
            AddDocWithRanks(writer, "b", 10);
            AddDocWithRanks(writer, "c", 30, 20);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(
            new TermQuery("title", "item"),
            3,
            SortField.SortedNumeric("rank", SortValueSelector.Max));

        Assert.Equal(3, results.TotalHits);
        Assert.True(results.IsPartial);
        var ids = results.ScoreDocs
            .Select(scoreDoc => searcher.GetStoredFields(scoreDoc.DocId)["id"][0])
            .ToArray();
        Assert.Equal(["b", "c", "a"], ids);
    }

    /// <summary>
    /// Verifies physical string sorting honours the maximum sorted-set selector.
    /// </summary>
    [Fact(DisplayName = "Index Sort: Sorted Set Max Selector Matches Sort Order")]
    public void IndexSort_SortedSetMaxSelector_MatchesSortOrder()
    {
        var dir = Path.Combine(_path, nameof(IndexSort_SortedSetMaxSelector_MatchesSortOrder));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);
        var sort = new SortField(SortFieldType.String, "tags", selector: SortValueSelector.Max);

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig
        {
            IndexSort = new IndexSort(sort)
        }))
        {
            AddDocWithTags(writer, "a", "a", "z");
            AddDocWithTags(writer, "b", "b", "m");
            AddDocWithTags(writer, "c", "c", "y");
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(new TermQuery("title", "item"), 3, sort);
        var ids = results.ScoreDocs
            .Select(scoreDoc => searcher.GetStoredFields(scoreDoc.DocId)["id"][0])
            .ToArray();

        Assert.Equal(["b", "c", "a"], ids);
        Assert.Equal(["b", "c", "a"], OnDisk(searcher, "id"));
    }

    /// <summary>
    /// Verifies the Index Sort: Text Search Still Works scenario.
    /// </summary>
    [Fact(DisplayName = "Index Sort: Text Search Still Works")]
    public void IndexSort_TextSearchStillWorks()
    {
        var dir = Path.Combine(_path, nameof(IndexSort_TextSearchStillWorks));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        var config = new IndexWriterConfig
        {
            IndexSort = new IndexSort(SortField.Numeric("price"))
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            AddDocWithPrice(writer, "hello world", 30.0);
            AddDocWithPrice(writer, "hello there", 10.0);
            AddDocWithPrice(writer, "goodbye world", 20.0);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var results = searcher.Search(new TermQuery("title", "hello"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(2, results.TotalHits);
    }

    /// <summary>
    /// Verifies the Index Sort: Constructor Rejects Score Type scenario.
    /// </summary>
    [Fact(DisplayName = "Index Sort: Constructor Rejects Score Type")]
    public void IndexSort_Constructor_RejectsScoreType()
    {
        Assert.Throws<ArgumentException>(() => new IndexSort(SortField.Score));
    }

    [Fact(DisplayName = "Index Sort: Constructor Rejects DocId Sorts")]
    public void IndexSort_Constructor_RejectsDocIdSorts()
    {
        Assert.Throws<ArgumentException>(() => new IndexSort(
            new SortField(SortFieldType.DocId, string.Empty)));
        Assert.Throws<ArgumentException>(() => new IndexSort(
            new SortField(SortFieldType.DocId, string.Empty, descending: true)));
    }

    /// <summary>
    /// Verifies the Index Sort: Constructor Rejects Empty scenario.
    /// </summary>
    [Fact(DisplayName = "Index Sort: Constructor Rejects Empty")]
    public void IndexSort_Constructor_RejectsEmpty()
    {
        Assert.Throws<ArgumentException>(() => new IndexSort());
    }

    /// <summary>The stored values of a field in the order of the documents in the index.</summary>
    private static string[] OnDisk(IndexSearcher searcher, string field)
        => [.. Enumerable.Range(0, searcher.Stats.TotalDocCount).Select(document => searcher.GetStoredFields(document)[field][0])];

    private static List<double> GetStoredDoubles(IndexSearcher searcher, TopDocs results, string field)
    {
        var values = new List<double>();
        foreach (var scoreDoc in results.ScoreDocs)
        {
            var stored = searcher.GetStoredFields(scoreDoc.DocId);
            if (stored.TryGetValue(field, out var vals) && vals.Count > 0)
                values.Add(double.Parse(vals[0], System.Globalization.CultureInfo.InvariantCulture));
        }
        return values;
    }

    private static List<string> GetStoredStrings(IndexSearcher searcher, TopDocs results, string field)
    {
        var values = new List<string>();
        foreach (var scoreDoc in results.ScoreDocs)
        {
            var stored = searcher.GetStoredFields(scoreDoc.DocId);
            if (stored.TryGetValue(field, out var vals) && vals.Count > 0)
                values.Add(vals[0]);
        }
        return values;
    }

    private static void SetLegacySortMetadata(string segmentPath, string serialisedSortField)
    {
        OldIndexFormat.RemoveFileRecords(Path.GetDirectoryName(segmentPath)!);
        var metadata = JsonNode.Parse(File.ReadAllText(segmentPath))?.AsObject()
            ?? throw new InvalidDataException($"Could not read segment metadata from '{segmentPath}'.");
        metadata["IndexSortFields"] = JsonSerializer.SerializeToNode(new[] { serialisedSortField });
        File.WriteAllText(segmentPath, metadata.ToJsonString());
    }

    private static void AddDocWithPrice(IndexWriter writer, string title, double price)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("title", title));
        doc.Add(new NumericField("price", price));
        writer.AddDocument(doc);
    }

    private static void AddDocWithCategory(IndexWriter writer, string name, string category)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("name", name));
        doc.Add(new StringField("category", category));
        writer.AddDocument(doc);
    }

    private static void AddDocWithRanks(IndexWriter writer, string id, params double[] ranks)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("title", "item"));
        doc.Add(new StringField("id", id));
        foreach (double rank in ranks)
            doc.Add(new NumericField("rank", rank));
        writer.AddDocument(doc);
    }

    private static void AddDocWithTags(IndexWriter writer, string id, params string[] tags)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("title", "item"));
        doc.Add(new StringField("id", id));
        foreach (string tag in tags)
        {
            doc.Add(new StringField(
                "tags", tag, stored: false, boost: 1.0f, docValues: StringDocValues.SortedSet));
        }
        writer.AddDocument(doc);
    }
}
