using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// The default merge policy leaves large segments alone when small ones change. Before 4.2.2 one update
/// committed ten times, or a soft delete still being kept, rewrote the whole index.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class TieredMergeRewriteTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int LargeSegmentDocuments = 2_000;

    [Fact(DisplayName = "Updating one document over and over does not rewrite the large segment")]
    public void RepeatedUpdates_DoNotRewriteTheLargeSegment()
    {
        string path = NewPath();
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { MaxBufferedDocs = 10_000 });
        for (int i = 0; i < LargeSegmentDocuments; i++)
            writer.AddDocument(Document(i, "original"));
        writer.Commit();
        string large = Assert.Single(SegmentIds(path));

        for (int round = 0; round < 25; round++)
        {
            writer.UpdateDocument("id", "0", Document(0, $"round{round}"));
            writer.Commit();
            writer.WaitForMerges();
        }

        writer.Commit();
        Assert.Contains(large, SegmentIds(path));
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, searcher.Search(new TermQuery("body", "round24"), 10).TotalHits);
        Assert.Equal(LargeSegmentDocuments - 1, searcher.Search(new TermQuery("body", "original"), 10_000).TotalHits);
    }

    [Fact(DisplayName = "Soft deletes still being kept do not cause a merge at every commit, and expired ones are removed")]
    public void KeptSoftDeletes_DoNotCauseRepeatedMerges()
    {
        string path = NewPath();
        IndexWriterConfig Config(double retentionSeconds) => new()
        {
            SoftDeletesEnabled = true,
            SoftDeleteRetentionSeconds = retentionSeconds,
            MaxBufferedDocs = 10_000,
        };

        string softDeleted;
        using (var writer = new IndexWriter(new MMapDirectory(path), Config(86_400)))
        {
            for (int i = 0; i < 100; i++)
                writer.AddDocument(Document(i, "first"));
            writer.Commit();
            softDeleted = Assert.Single(SegmentIds(path));
            for (int i = 0; i < 40; i++)
                writer.SoftDeleteDocuments(new TermQuery("id", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            writer.Commit();

            for (int i = 100; i < 108; i++)
            {
                writer.AddDocument(Document(i, "later"));
                writer.Commit();
                writer.WaitForMerges();
                Assert.Contains(softDeleted, SegmentIds(path));
            }
        }

        // Once the soft deletes have expired, the next commit may merge the segment and remove them.
        using (var writer = new IndexWriter(new MMapDirectory(path), Config(0.001)))
        {
            SoftDeleteTiming.WaitForMillisecondRetention();
            writer.AddDocument(Document(200, "later"));
            writer.Commit();
            writer.WaitForMerges();
            writer.Commit();
        }

        Assert.DoesNotContain(softDeleted, SegmentIds(path));
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(60, searcher.Search(new TermQuery("body", "first"), 1_000).TotalHits);
        Assert.Equal(69, searcher.Stats.TotalDocCount);
    }

    private static LeanDocument Document(int id, string body)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        document.Add(new TextField("body", $"{body} text for document {id}"));
        return document;
    }

    private static IReadOnlyList<string> SegmentIds(string path) =>
        Rowles.LeanCorpus.Index.IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!.SegmentIds;

    private string NewPath()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
