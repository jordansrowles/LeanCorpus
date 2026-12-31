using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Numeric sort-key resolution: exact rankings for single, multiple and missing values across segments,
/// and allocation that does not grow with the number of candidate documents.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SortedNumericResolutionTests : IClassFixture<TestDirectoryFixture>
{
    private const long AboveDoublePrecision = 9_007_199_254_740_992L; // 2^53
    private const int DocumentCount = 40;
    private readonly TestDirectoryFixture _fixture;

    public SortedNumericResolutionTests(TestDirectoryFixture fixture) => _fixture = fixture;

    public static TheoryData<bool, SortValueSelector, bool> Sorts
    {
        get
        {
            var data = new TheoryData<bool, SortValueSelector, bool>();
            foreach (bool int64 in new[] { false, true })
            foreach (var selector in new[] { SortValueSelector.Min, SortValueSelector.Max })
            foreach (bool descending in new[] { false, true })
                data.Add(int64, selector, descending);
            return data;
        }
    }

    [Theory(DisplayName = "Sorted Numeric: Ranks Single, Multiple And Missing Values Exactly Across Segments")]
    [MemberData(nameof(Sorts))]
    public void RanksSingleMultipleAndMissingValuesExactly(bool int64, SortValueSelector selector, bool descending)
    {
        string path = Path.Combine(_fixture.Path, $"ranking-{int64}-{selector}-{descending}");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance }))
        {
            for (int id = 0; id < DocumentCount; id++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture), stored: true));
                if (id % 7 != 0)
                {
                    // Every third document also has a second, lower value; every seventh has none.
                    document.Add(new NumericField("double", (id % 5) * 1.25, stored: false));
                    document.Add(new Int64Field("long", AboveDoublePrecision + (id % 5), stored: false));
                    if (id % 3 == 0)
                    {
                        document.Add(new NumericField("double", -id - 0.5, stored: false));
                        document.Add(new Int64Field("long", -id, stored: false));
                    }
                }
                writer.AddDocument(document);
                if (id % 10 == 9)
                    writer.Commit();
            }
        }

        using var reader = new MMapDirectory(path);
        using var searcher = new IndexSearcher(reader);
        var sort = int64
            ? SortField.SortedInt64("long", selector, descending)
            : SortField.SortedNumeric("double", selector, descending);
        int[] ranked = searcher.Search(new MatchAllDocsQuery(), DocumentCount, sort).ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], CultureInfo.InvariantCulture))
            .ToArray();

        decimal Key(int id)
        {
            // A document without a value sorts as nought.
            if (id % 7 == 0)
                return 0;
            decimal first = int64 ? AboveDoublePrecision + id % 5 : (decimal)((id % 5) * 1.25);
            decimal second = int64 ? -id : (decimal)(-id - 0.5);
            if (id % 3 != 0)
                return first;
            return selector == SortValueSelector.Min ? Math.Min(first, second) : Math.Max(first, second);
        }

        var all = Enumerable.Range(0, DocumentCount);
        int[] expected = (descending
            ? all.OrderByDescending(Key).ThenBy(static id => id)
            : all.OrderBy(Key).ThenBy(static id => id)).ToArray();

        Assert.Equal(DocumentCount, ranked.Length);
        Assert.Equal(expected, ranked);
    }

    [Fact(DisplayName = "Sorted Numeric: Allocation Does Not Grow With Candidate Count")]
    public void AllocationDoesNotGrowWithCandidateCount()
    {
        double small = BytesPerSortedSearch(1_000);
        double large = BytesPerSortedSearch(10_000);

        // Before the single-value path, allocation grew by about 160 bytes per candidate.
        Assert.True(large <= small * 1.1 + 512,
            $"Sorted search allocated {large:F0} B at 10,000 candidates against {small:F0} B at 1,000.");
    }

    private double BytesPerSortedSearch(int count)
    {
        string path = Path.Combine(_fixture.Path, $"allocation-{count}");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            for (int id = 0; id < count; id++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture), stored: true));
                document.Add(new Int64Field("n", id, stored: false));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var reader = new MMapDirectory(path);
        using var searcher = new IndexSearcher(reader);
        var query = new MatchAllDocsQuery();
        var sort = SortField.Int64("n", descending: true);
        int[] top = searcher.Search(query, 10, sort).ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal(Enumerable.Range(count - 10, 10).Reverse(), top);

        for (int i = 0; i < 50; i++)
            searcher.Search(query, 10, sort);

        const int Iterations = 100;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Iterations; i++)
            searcher.Search(query, 10, sort);
        return (GC.GetAllocatedBytesForCurrentThread() - start) / (double)Iterations;
    }
}
