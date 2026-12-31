using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Reading the number trees of a segment: searches at the same time do not disturb each other, and values that are not
/// numbers (NaN) never hide or lose the ordinary numbers beside them.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class NumericPointReadTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    #region Searches at the same time

    [Fact(DisplayName = "Number Trees: Range and set searches at the same time return the same results as one by one")]
    public async Task SearchesAtTheSameTimeAgree()
    {
        const int documents = 20_000;
        string path = NewPath();
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { BKDMaxLeafSize = 32 }))
        {
            for (int i = 0; i < documents; i++)
            {
                var document = new LeanDocument();
                document.Add(new NumericField("price", i));
                document.Add(new Int64Field("tick", i));
                writer.AddDocument(document);
            }
            writer.Commit();
            writer.ForceMerge(1);
        }

        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        var wrong = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int round = 0; round < 150; round++)
            {
                int from = (worker * 1_931 + round * 397) % (documents - 2_000);
                int expected = 500 + worker * 100;
                int to = from + expected - 1;
                Check("double range", expected, new RangeQuery("price", from, to));
                Check("integer range", expected, new Int64RangeQuery("tick", from, to));
                if (round % 10 == 0)
                {
                    Check("double set", 3, new PointInSetQuery("price", from, from + 7d, to));
                    Check("integer set", 3, new Int64PointInSetQuery("tick", from, from + 7L, to));
                }
            }
        }, Ct)));
        Assert.True(wrong.IsEmpty, $"{wrong.Count} searches were wrong, such as: {string.Join("; ", wrong.Take(3))}");

        void Check(string kind, int expected, Query query)
        {
            try
            {
                int count = searcher.Count(query);
                if (count != expected)
                    wrong.Add($"{kind} found {count}, not {expected}");
            }
            catch (Exception failure)
            {
                wrong.Add($"{kind} failed with {failure.GetType().Name}: {failure.Message}");
            }
        }
    }

    [Fact(DisplayName = "Number Trees: A search inside another search's callback does not move the outer one")]
    public void NestedSearchDoesNotMoveTheOuterOne()
    {
        string path = NewPath();
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { BKDMaxLeafSize = 2 }))
        {
            for (int i = 1; i <= 9; i++)
            {
                var document = new LeanDocument();
                document.Add(new NumericField("price", i));
                document.Add(new Int64Field("tick", i));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());

        var prices = new List<double>();
        Assert.True(reader.VisitNumericRange("price", 2, 8, (_, value) =>
        {
            prices.Add(value);
            Assert.Equal(9, reader.GetNumericRange("price", 0, 10).Count);
        }));
        Assert.Equal([2, 3, 4, 5, 6, 7, 8], prices);

        var ticks = new List<long>();
        Assert.True(reader.VisitInt64Range("tick", 2, 8, (_, value) =>
        {
            ticks.Add(value);
            Assert.Equal(9, reader.GetInt64Range("tick", 0, 10).Count);
        }));
        Assert.Equal([2, 3, 4, 5, 6, 7, 8], ticks);
    }

    #endregion

    #region Values that are not numbers

    [Theory(DisplayName = "Number Trees: Repeated values beside NaN are found before and after merges")]
    [InlineData(FieldUsage.Sort)]
    [InlineData(FieldUsage.None)]
    public void RepeatedValuesBesideNaNSurviveMerges(FieldUsage usage)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            BKDMaxLeafSize = 2,
            MergePolicy = NoMergePolicy.Instance,
            Schema = new IndexSchema { DefaultUsage = usage },
        });
        Add(double.NaN, double.NaN, 7, 99);
        writer.Commit();
        Add(100);
        writer.Commit();

        for (int merges = 0; merges < 3; merges++)
        {
            Assert.Equal(1, Hits(directory, new PointInSetQuery("n", 7d)));
            Assert.Equal(1, Hits(directory, new RangeQuery("n", 6, 8)));
            Assert.Equal(2, Hits(directory, new RangeQuery("n", 0, 1_000)));
            Assert.Equal(0, Hits(directory, new RangeQuery("n", 8, 98)));
            writer.ForceMerge(1);
            Add(5_000 + merges);
            writer.Commit();
        }

        void Add(params double[] values)
        {
            var document = new LeanDocument();
            foreach (double value in values)
                document.Add(new NumericField("n", value, stored: false));
            writer.AddDocument(document);
        }
    }

    [Theory(DisplayName = "Number Trees: A range finds every number whatever share of the documents holds NaN")]
    [InlineData(10)]
    [InlineData(50)]
    [InlineData(90)]
    public void RangeFindsNumbersBesideNaN(int percentNaN)
    {
        string path = NewPath();
        int numbers = 0;
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { BKDMaxLeafSize = 16 }))
        {
            for (int i = 0; i < 1_000; i++)
            {
                bool isNumber = i % 100 >= percentNaN;
                if (isNumber)
                    numbers++;
                var document = new LeanDocument();
                document.Add(new NumericField("n", isNumber ? i : double.NaN));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        Assert.Equal(numbers, Hits(directory, new RangeQuery("n", 0, 1_000)));
        Assert.Equal(numbers, Hits(directory, new RangeQuery("n", double.NegativeInfinity, double.PositiveInfinity)));
    }

    [Theory(DisplayName = "Number Trees: Visiting every point returns every point, NaN included")]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(512)]
    public void VisitAllReturnsEveryPoint(int leafSize)
    {
        var points = new List<(double Value, int DocId)>();
        double[] values = [double.NaN, double.NegativeInfinity, -1, -0.0, 0, 7, double.MaxValue, double.PositiveInfinity, double.NaN, double.NaN];
        for (int i = 0; i < 50; i++)
            points.Add((values[i % values.Length], i));
        string file = Path.Combine(NewPath(), "points.bkd");
        BKDWriter.Write(file, new Dictionary<string, List<(double, int)>> { ["n"] = [.. points] }, leafSize);

        using var reader = BKDReader.Open(file);
        var seen = new List<(double Value, int DocId)>();
        Assert.True(reader.VisitAll("n", (docId, value) => seen.Add((value, docId))));
        Assert.False(reader.VisitAll("absent", (_, _) => Assert.Fail("No such field.")));
        Assert.Equal(points.OrderBy(static point => point.DocId), seen.OrderBy(static point => point.DocId));
    }

    #endregion

    private static int Hits(MMapDirectory directory, Query query)
    {
        using var searcher = new IndexSearcher(directory);
        return searcher.Count(query);
    }

    private string NewPath()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
