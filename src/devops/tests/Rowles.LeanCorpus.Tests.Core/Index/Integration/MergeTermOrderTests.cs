using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Segment dictionaries enumerate terms in UTF-8 byte order, so a merge must order terms the same way.
/// U+E000 to U+FFFF sorts after supplementary characters in UTF-16 but before them in UTF-8, which is
/// where the two orders disagree.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MergeTermOrderTests : IClassFixture<TestDirectoryFixture>
{
    // FULLWIDTH LATIN SMALL LETTER X: UTF-16 FF58, UTF-8 EF BD 98.
    private const string FullWidthX = "ｘ";
    // MATHEMATICAL ITALIC SMALL X: UTF-16 D835 DC65, UTF-8 F0 9D 91 A5.
    private const string ItalicX = "\U0001D465";
    // GRINNING FACE: UTF-16 D83D DE00, UTF-8 F0 9F 98 80.
    private const string Grin = "\U0001F600";

    private readonly TestDirectoryFixture _fixture;

    public MergeTermOrderTests(TestDirectoryFixture fixture) => _fixture = fixture;

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact(DisplayName = "ForceMerge keeps terms that differ in UTF-8 and UTF-16 order")]
    public void ForceMerge_TermsWhereUtf8AndUtf16OrderDiffer_MergesAndFindsEveryTerm()
    {
        using var directory = new MMapDirectory(SubDir("force_merge_utf8_order"));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            Add(writer, "a", FullWidthX);
            Add(writer, "b", ItalicX);
            writer.Commit();
            Add(writer, "c", ItalicX);
            writer.Commit();

            writer.ForceMerge(1);
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(["a"], Find(searcher, FullWidthX));
        Assert.Equal(["b", "c"], Find(searcher, ItalicX));
    }

    [Fact(DisplayName = "ForceMerge returns each term's own documents after a non-increasing FST output")]
    public void ForceMerge_SupplementaryTermBeforeFullWidthTerm_DoesNotAnswerWithAnotherTermsPostings()
    {
        using var directory = new MMapDirectory(SubDir("force_merge_fst_outputs"));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            Add(writer, "a", Grin);
            writer.Commit();
            Add(writer, "b", FullWidthX);
            Add(writer, "c", FullWidthX);
            writer.Commit();

            writer.ForceMerge(1);
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(["a"], Find(searcher, Grin));
        Assert.Equal(["b", "c"], Find(searcher, FullWidthX));
    }

    [Fact(DisplayName = "Background merge keeps the writer usable for terms that differ in UTF-8 and UTF-16 order")]
    public async Task BackgroundMerge_TermsWhereUtf8AndUtf16OrderDiffer_DoesNotFailTheWriter()
    {
        using var directory = new MMapDirectory(SubDir("background_merge_utf8_order"));
        var metrics = new Rowles.LeanCorpus.Diagnostics.DefaultMetricsCollector();
        var config = new IndexWriterConfig
        {
            Metrics = metrics,
            MergePolicy = new TieredMergePolicy(2),
            MergeThrottleSegments = 2,
        };

        using (var writer = new IndexWriter(directory, config))
        {
            Add(writer, "a", FullWidthX);
            Add(writer, "b", ItalicX);
            await writer.CommitAsync(TestContext.Current.CancellationToken);
            Add(writer, "c", ItalicX);
            await writer.CommitAsync(TestContext.Current.CancellationToken);

            // Two committed segments reach the throttle, so this call waits for the background merge.
            // A failed merge marks the writer unusable and this call throws.
            Add(writer, "d", ItalicX);
            await writer.CommitAsync(TestContext.Current.CancellationToken);

            var merge = writer.MergeTask;
            if (merge is not null)
                await merge.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(["a"], Find(searcher, FullWidthX));
        Assert.Equal(["b", "c", "d"], Find(searcher, ItalicX));
        Assert.True(metrics.GetSnapshot().MergeCount > 0, "Nothing was merged.");
    }

    private static void Add(IndexWriter writer, string id, string term)
    {
        var doc = new LeanDocument();
        doc.Add(new StringField("id", id, stored: true));
        doc.Add(new StringField("tag", term, stored: false));
        writer.AddDocument(doc);
    }

    private static string[] Find(IndexSearcher searcher, string term)
    {
        var hits = searcher.Search(new TermQuery("tag", term), 10, TestContext.Current.CancellationToken);
        return hits.ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0])
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
