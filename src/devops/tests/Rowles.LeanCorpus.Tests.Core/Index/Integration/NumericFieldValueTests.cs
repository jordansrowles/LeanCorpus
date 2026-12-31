using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Document.Json;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Every value of a repeated numeric field can be found by range and set queries, each document once (ADR065), and a
/// document that indexes a numeric field without doc values reads as missing, not as zero, when other documents in the
/// same segment store doc values for that field. Checked after a flush and after a merge.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class NumericFieldValueTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory(DisplayName = "A range search finds every value of a repeated numeric field")]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedNumericField_EveryValueIsSearchable(bool merged)
    {
        string path = Build(merged, document =>
        {
            document.Add(new NumericField("price", 5));
            document.Add(new NumericField("price", 50));
        });

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, searcher.Search(new RangeQuery("price", 0, 10), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new RangeQuery("price", 40, 60), 10).TotalHits);
        Assert.Equal(0, searcher.Search(new RangeQuery("price", 11, 39), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new RangeQuery("price", 0, 100), 10).TotalHits);
    }

    [Theory(DisplayName = "A range search finds every value of a repeated 64-bit integer field")]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedInt64Field_EveryValueIsSearchable(bool merged)
    {
        string path = Build(merged, document =>
        {
            document.Add(new Int64Field("tick", 5));
            document.Add(new Int64Field("tick", 50));
        });

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, searcher.Search(new Int64RangeQuery("tick", 0, 10), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new Int64RangeQuery("tick", 40, 60), 10).TotalHits);
        Assert.Equal(0, searcher.Search(new Int64RangeQuery("tick", 11, 39), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new Int64RangeQuery("tick", 0, 100), 10).TotalHits);
    }

    [Theory(DisplayName = "An excluded bound on the last value still finds an earlier value inside the range")]
    [InlineData(false)]
    [InlineData(true)]
    public void ExcludedBoundOnLastValue_EarlierValueStillMatches(bool merged)
    {
        string path = Build(merged, document =>
        {
            document.Add(new NumericField("price", 12));
            document.Add(new NumericField("price", 10));
        });

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, searcher.Search(new RangeQuery("price", 10, 20, includeMin: false), 10).TotalHits);
        Assert.Equal(0, searcher.Search(new RangeQuery("price", 10, 12, includeMin: false, includeMax: false), 10).TotalHits);
    }

    [Theory(DisplayName = "Set queries and Boolean range clauses find an earlier value, each document once")]
    [InlineData(false)]
    [InlineData(true)]
    public void SetAndBooleanQueries_FindEarlierValuesOnce(bool merged)
    {
        string path = Build(merged, document =>
        {
            document.Add(new NumericField("price", 5));
            document.Add(new NumericField("price", 50));
            document.Add(new Int64Field("tick", 7));
            document.Add(new Int64Field("tick", 70));
        });

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, searcher.Search(new PointInSetQuery("price", 5), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new PointInSetQuery("price", 5, 50), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new Int64PointInSetQuery("tick", 7, 70), 10).TotalHits);
        var both = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "repeated"), Occur.Must)
            .Add(new RangeQuery("price", 0, 100), Occur.Must)
            .Add(new Int64RangeQuery("tick", 0, 10), Occur.Must)
            .Build();
        Assert.Equal(1, searcher.Search(both, 10).TotalHits);
    }

    [Theory(DisplayName = "A repeated value without doc values survives a merge when the document's other values have them")]
    [InlineData(false)]
    [InlineData(true)]
    public void SomeValuesWithoutDocValues_EveryValueIsSearchable(bool merged)
    {
        string path = Build(merged, document =>
        {
            document.Add(new NumericField("price", 5, false, 1, storeDocValues: false));
            document.Add(new NumericField("price", 10));
            document.Add(new NumericField("price", 50));
            document.Add(new Int64Field("tick", 5, false, 1, storeDocValues: false));
            document.Add(new Int64Field("tick", 10));
            document.Add(new Int64Field("tick", 50));
        });

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        foreach (int value in new[] { 5, 10, 50 })
        {
            Assert.Equal(1, searcher.Search(new RangeQuery("price", value, value), 10).TotalHits);
            Assert.Equal(1, searcher.Search(new Int64RangeQuery("tick", value, value), 10).TotalHits);
        }
    }

    [Theory(DisplayName = "Repeated numeric fields named like coordinates keep every value")]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void NamesLikeCoordinates_EveryValueIsSearchable(bool merged, bool storeDocValues)
    {
        string path = Build(merged, document =>
        {
            document.Add(new NumericField("shop_lat", 51.5, false, 1, storeDocValues));
            document.Add(new NumericField("shop_lat", 53.4, false, 1, storeDocValues));
            document.Add(new NumericField("shop_lon", -0.1, false, 1, storeDocValues));
            document.Add(new NumericField("shop_lon", -2.2, false, 1, storeDocValues));
        });

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, searcher.Search(new RangeQuery("shop_lat", 51, 52), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new RangeQuery("shop_lat", 53, 54), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new RangeQuery("shop_lon", -1, 0), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new RangeQuery("shop_lon", -3, -2), 10).TotalHits);
    }

    [Fact(DisplayName = "Repeated values stay searchable on a sorted index, and deleted documents are not found")]
    public void RepeatedValues_IndexSortAndDeletes()
    {
        string path = NewPath();
        var config = new IndexWriterConfig { IndexSort = new IndexSort(SortField.Numeric("rank")) };
        using (var writer = new IndexWriter(new MMapDirectory(path), config))
        {
            for (int i = 0; i < 20; i++)
            {
                var document = Document($"doc{i}", new NumericField("rank", 20 - i));
                document.Add(new NumericField("price", 1_000 + i));
                document.Add(new NumericField("price", 2_000 + i));
                writer.AddDocument(document);
            }
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("id", "doc3"));
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var hits = searcher.Search(new RangeQuery("price", 1_005, 1_005), 10);
        Assert.Equal("doc5", searcher.GetStoredFields(Assert.Single(hits.ScoreDocs).DocId)["id"][0]);
        Assert.Equal(0, searcher.Search(new RangeQuery("price", 1_003, 1_003), 10).TotalHits);
        Assert.Equal(19, searcher.Search(new RangeQuery("price", 1_000, 1_100), 100).TotalHits);
    }

    [Fact(DisplayName = "A merge restores earlier values from doc values in a segment written before companion points")]
    public void SegmentWithoutCompanionPoints_IsRepairedByMerge()
    {
        string path = NewPath();
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            var document = Document("repeated");
            document.Add(new NumericField("price", 0));
            document.Add(new NumericField("price", 5));
            document.Add(new NumericField("price", 50));
            document.Add(new Int64Field("tick", 0));
            document.Add(new Int64Field("tick", 7));
            document.Add(new Int64Field("tick", 70));
            writer.AddDocument(document);
            writer.Commit();
        }

        RemoveCompanionPoints(path);
        using (var searcher = new IndexSearcher(new MMapDirectory(path)))
            Assert.Equal(0, searcher.Search(new RangeQuery("price", 0, 10), 10).TotalHits);

        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(Document("other"));
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
        }

        using var repaired = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, repaired.Search(new RangeQuery("price", 1, 10), 10).TotalHits);
        Assert.Equal(1, repaired.Search(new RangeQuery("price", -1, 1), 10).TotalHits);
        Assert.Equal(1, repaired.Search(new Int64RangeQuery("tick", 1, 10), 10).TotalHits);
        Assert.Equal(1, repaired.Search(new Int64RangeQuery("tick", -1, 1), 10).TotalHits);
    }

    [Fact(DisplayName = "A JSON array of numbers is searchable through every element")]
    public void JsonNumberArray_EveryElementIsSearchable()
    {
        string path = NewPath();
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(JsonDocumentMapper.FromJsonString("""{"id":"json","prices":[5.5,50.5],"counts":[7,70]}"""));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, searcher.Search(new RangeQuery("prices", 0, 10), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new Int64RangeQuery("counts", 0, 10), 10).TotalHits);
    }

    [Theory(DisplayName = "A repeated geo point keeps no earlier latitude or longitude points, so coordinates are not mixed")]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedGeoPoint_HasNoCompanionPoints(bool merged)
    {
        string path = Build(merged, document =>
        {
            document.Add(new GeoPointField("place", 10, 20));
            document.Add(new GeoPointField("place", 30, 40));
        });

        foreach (string bkd in Directory.GetFiles(path, "*.bkd"))
        {
            using var reader = BKDReader.Open(bkd);
            Assert.DoesNotContain(reader.FieldNames, name => name.Contains('\u001F'));
        }
    }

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

    /// <summary>Indexes one document built by <paramref name="fill"/>, after an unrelated one when merging.</summary>
    private string Build(bool merged, Action<LeanDocument> fill)
    {
        string path = NewPath();
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig());
        var document = Document("repeated");
        fill(document);
        writer.AddDocument(document);
        Finish(writer, merged);
        return path;
    }

    /// <summary>Rewrites every point tree without its companion entries, as releases before 4.3 wrote them.</summary>
    private static void RemoveCompanionPoints(string path)
    {
        foreach (string file in Directory.GetFiles(path, "*.bkd"))
        {
            var fields = new Dictionary<string, List<(double Value, int DocId)>>(StringComparer.Ordinal);
            using (var reader = BKDReader.Open(file))
            {
                foreach (string field in reader.FieldNames.Where(static name => !name.Contains('\u001F')))
                {
                    var points = new List<(double Value, int DocId)>();
                    reader.VisitRange(field, double.NegativeInfinity, double.PositiveInfinity, (docId, value) => points.Add((value, docId)));
                    fields[field] = points;
                }
            }
            BKDWriter.Write(file, fields);
        }

        foreach (string file in Directory.GetFiles(path, "*.bkdl"))
        {
            var fields = new Dictionary<string, List<(long Value, int DocId)>>(StringComparer.Ordinal);
            using (var reader = Int64BKDReader.Open(file))
            {
                foreach (string field in reader.FieldNames.Where(static name => !name.Contains('\u001F')))
                {
                    var points = new List<(long Value, int DocId)>();
                    reader.VisitRange(field, long.MinValue, long.MaxValue, (docId, value) => points.Add((value, docId)));
                    fields[field] = points;
                }
            }
            Int64BKDWriter.Write(file, fields);
        }
    }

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
