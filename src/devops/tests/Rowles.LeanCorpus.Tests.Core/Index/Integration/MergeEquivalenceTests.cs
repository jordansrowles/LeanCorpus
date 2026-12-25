using System.Globalization;
using System.Text.Json;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Verifies that every query feature produces identical results whether the index
/// consists of many small segments or those same segments merged into one.
/// Complements <see cref="MergeCorrectnessTests"/> which focuses on deletions
/// and <see cref="SegmentMergerTests"/> which focuses on codec file survival.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MergeEquivalenceTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public MergeEquivalenceTests(TestDirectoryFixture fixture) => _fixture = fixture;

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        return path;
    }

    #region Queries

    [Fact(DisplayName = "Term query: merging keeps the same documents")]
    public void TermQuery_ReturnsSameDocumentsAfterMerge()
        => CheckBeforeAndAfterMerge("term", BuildTextDocs(24), static searcher =>
            AssertMatches(searcher, new TermQuery("body", "fox"), [0, 3, 6, 9, 12, 15, 18, 21]));

    [Fact(DisplayName = "Numeric range query: merging keeps the same documents")]
    public void NumericRangeQuery_ReturnsSameDocumentsAfterMerge()
        => CheckBeforeAndAfterMerge("range", BuildNumericDocs(30), static searcher =>
            AssertMatches(searcher, new RangeQuery("price", 5, 14), Enumerable.Range(5, 10)));

    [Fact(DisplayName = "Boolean AND query: merging keeps the same documents")]
    public void BooleanAndQuery_ReturnsSameDocumentsAfterMerge()
        => CheckBeforeAndAfterMerge("boolean", BuildTagDocs(20), static searcher =>
            AssertMatches(
                searcher,
                new BooleanQuery.Builder()
                    .Add(new TermQuery("tag", "alpha"), Occur.Must)
                    .Add(new TermQuery("tag", "beta"), Occur.Must)
                    .Build(),
                [2, 6, 10, 14, 18]));

    #endregion

    #region Facets, aggregations and collapsing

    [Fact(DisplayName = "Facets: merging keeps every bucket count")]
    public void Facets_ReturnSameBucketsAfterMerge()
        => CheckBeforeAndAfterMerge("facets", BuildCategoryDocs(17), static searcher =>
        {
            var (results, facets) = searcher.SearchWithFacets(new TermQuery("body", "item"), 200, "category");
            Assert.Equal(17, results.TotalHits);
            Assert.Equal(
                ["alpha:6", "beta:6", "gamma:5"],
                Assert.Single(facets).Buckets.Select(static b => $"{b.Value}:{b.Count}").Order(StringComparer.Ordinal));
        });

    [Fact(DisplayName = "Aggregations: merging keeps the sum and count")]
    public void Aggregations_ReturnSameTotalsAfterMerge()
        => CheckBeforeAndAfterMerge("aggregations", BuildNumericBodyDocs(20), static searcher =>
        {
            var (_, aggregations) = searcher.SearchWithAggregations(
                new TermQuery("body", "item"), 200, new AggregationRequest("price_sum", "price"));
            var total = Assert.Single(aggregations);
            Assert.Equal((190, 20L), ((int)total.Sum, (long)total.Count));
        });

    [Fact(DisplayName = "Collapse: merging keeps one document for each category")]
    public void Collapse_ReturnsOneDocumentPerCategoryAfterMerge()
        => CheckBeforeAndAfterMerge("collapse", BuildCategoryDocs(15), static searcher =>
        {
            var results = searcher.SearchWithCollapse(new TermQuery("body", "item"), 200, new CollapseField("category"));
            Assert.Equal(3, results.TotalHits);
            Assert.Equal([0, 1, 2], Ids(searcher, results).Select(static id => int.Parse(id, CultureInfo.InvariantCulture) % 3).Order());
        });

    #endregion

    // ---- deletions survive merge ----

    /// <summary>
    /// Verifies the Deleted Documents: Are Still Excluded After Merge scenario.
    /// </summary>
    [Fact(DisplayName = "Deleted Documents: Are Still Excluded After Merge")]
    public void DeletedDocuments_AreStillExcludedAfterMerge()
    {
        var dir = SubDir("del-merge");
        var mmap = new MMapDirectory(dir);

        // Write 6 single-doc segments and delete half.
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            MaxBufferedDocs = 1,
            MergePolicy = NoMergePolicy.Instance,
        }))
        {
            for (int i = 0; i < 6; i++)
            {
                var d = new LeanDocument();
                d.Add(new TextField("body", i < 3 ? "keeper" : "victim"));
                writer.AddDocument(d);
                writer.Commit();
            }
            writer.DeleteDocuments(new TermQuery("body", "victim"));
            writer.Commit();
        }

        // Merge deterministically.
        var sourceSegments = IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: false)!
            .SegmentInfos
            .OrderBy(s => int.Parse(s.SegmentId.AsSpan("seg_".Length)))
            .ToList();

        int nextOrdinal = sourceSegments.Max(s => int.Parse(s.SegmentId.AsSpan("seg_".Length))) + 1;
        var merger = new SegmentMerger(mmap, mergeThreshold: sourceSegments.Count);
        var result = merger.MaybeMerge(sourceSegments, ref nextOrdinal);

        var mergedSeg = result.First(
            candidate => sourceSegments.All(src => src.SegmentId != candidate.SegmentId));

        int generation = Directory.GetFiles(dir, "segments_*")
            .Select(f => int.TryParse(Path.GetFileName(f).AsSpan("segments_".Length), out int g) ? g : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;

        File.WriteAllText(
            Path.Combine(dir, $"segments_{generation}"),
            JsonSerializer.Serialize(new { Segments = new[] { mergedSeg.SegmentId }, Generation = generation }));

        var activeIds = new HashSet<string>(result.Select(s => s.SegmentId), StringComparer.Ordinal);
        foreach (var seg in sourceSegments.Where(s => !activeIds.Contains(s.SegmentId)))
            merger.CleanupSegmentFiles(seg);

        using var searcher = new IndexSearcher(new MMapDirectory(dir));
        Assert.Equal(3, searcher.Search(new TermQuery("body", "keeper"), 20, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "victim"), 20, TestContext.Current.CancellationToken).TotalHits);
    }

    #region Helpers

    /// <summary>
    /// Writes each document to its own segment and runs <paramref name="check"/>, then merges
    /// them all into one segment and runs it again.
    /// </summary>
    private void CheckBeforeAndAfterMerge(string name, List<LeanDocument> docs, Action<IndexSearcher> check)
    {
        string path = SubDir("merge-equivalence-" + name);
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            MaxBufferedDocs = 1,
            MergePolicy = NoMergePolicy.Instance,
        }))
        {
            foreach (var doc in docs)
                writer.AddDocument(doc);
            writer.Commit();
        }

        Check(docs.Count);
        MergeAllSegments(path);
        Check(1);

        void Check(int segmentCount)
        {
            using var searcher = new IndexSearcher(new MMapDirectory(path));
            Assert.Equal(segmentCount, searcher.GetSegmentReaders().Count);
            check(searcher);
        }
    }

    /// <summary>Calls <see cref="SegmentMerger"/> directly, so the merge has finished when this returns.</summary>
    private static void MergeAllSegments(string path)
    {
        var mmap = new MMapDirectory(path);
        var sourceSegments = IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!.SegmentInfos;
        int nextOrdinal = sourceSegments.Max(static s => int.Parse(s.SegmentId.AsSpan("seg_".Length), CultureInfo.InvariantCulture)) + 1;
        var merger = new SegmentMerger(mmap, mergeThreshold: sourceSegments.Count);
        var merged = Assert.Single(merger.MaybeMerge([.. sourceSegments], ref nextOrdinal));
        Assert.DoesNotContain(sourceSegments, source => source.SegmentId == merged.SegmentId);

        int generation = Directory.GetFiles(path, "segments_*")
            .Select(static f => int.TryParse(Path.GetFileName(f).AsSpan("segments_".Length), out int g) ? g : 0)
            .Max() + 1;
        File.WriteAllText(
            Path.Combine(path, $"segments_{generation}"),
            JsonSerializer.Serialize(new { Segments = new[] { merged.SegmentId }, Generation = generation }));
        foreach (var source in sourceSegments)
            merger.CleanupSegmentFiles(source);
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

    #endregion

    #region Document builders

    private static List<LeanDocument> BuildTextDocs(int count)
    {
        var docs = new List<LeanDocument>(count);
        for (int i = 0; i < count; i++)
        {
            var d = NewDocument(i);
            d.Add(new TextField("body", i % 3 == 0 ? "the quick brown fox" : "lazy dog content"));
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

    private static List<LeanDocument> BuildNumericBodyDocs(int count)
    {
        var docs = new List<LeanDocument>(count);
        for (int i = 0; i < count; i++)
        {
            var d = NewDocument(i);
            d.Add(new TextField("body", "item"));
            d.Add(new NumericField("price", i));
            docs.Add(d);
        }
        return docs;
    }

    private static List<LeanDocument> BuildTagDocs(int count)
    {
        var cats = new[] { "alpha", "beta", "alpha beta", "gamma" };
        var docs = new List<LeanDocument>(count);
        for (int i = 0; i < count; i++)
        {
            var d = NewDocument(i);
            d.Add(new TextField("tag", cats[i % cats.Length]));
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
            d.Add(new NumericField("price", i));
            docs.Add(d);
        }
        return docs;
    }

    #endregion
}
