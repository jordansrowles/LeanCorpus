using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Opening a writer validates the latest commit once. Before 4.2.2 writer-side recovery validated it
/// twice, reading every segment file of the commit twice.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class WriterOpenReadsTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    [Fact(DisplayName = "Writer recovery validates each segment file of the commit once")]
    public void OpeningAWriter_ValidatesEachSegmentFileOnce()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        const int segments = 3;
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            for (int s = 0; s < segments; s++)
            {
                for (int i = 0; i < 5; i++)
                {
                    var document = new LeanDocument();
                    document.Add(new StringField("id", $"{s}-{i}"));
                    document.Add(new TextField("body", $"segment {s} document {i}"));
                    writer.AddDocument(document);
                }
                writer.Commit();
            }
        }

        string[] suffixes = [".dic", ".pos", ".fdt", ".fln"];
        // A rule whose occurrence never arrives counts matching opens without failing any.
        var rules = suffixes.Select(static suffix => new StorageRule(FileOperation.Open, StorageEffect.Fail, suffix, int.MaxValue)).ToArray();
        int committedSegments = Directory.GetFiles(path, "*.fdt").Length;
        Assert.Equal(segments, committedSegments);

        // Read-only recovery validates the commit once; writer-side recovery, which runs when a writer
        // opens, must open each file just as often. 4.2.1 validated twice on the writer side.
        int[] readOnly = CountOpens(path, rules, cleanupOrphans: false);
        int[] writerSide = CountOpens(path, rules, cleanupOrphans: true);
        for (int i = 0; i < suffixes.Length; i++)
        {
            Assert.True(readOnly[i] >= committedSegments, $"{suffixes[i]}: read-only recovery opened {readOnly[i]} files.");
            Assert.True(writerSide[i] == readOnly[i], $"{suffixes[i]}: writer recovery opened {writerSide[i]} files, read-only recovery {readOnly[i]}.");
        }

        // The writer still opens normally afterwards.
        using (new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
        }
    }

    private static int[] CountOpens(string path, StorageRule[] rules, bool cleanupOrphans)
    {
        using var plan = new StorageFaultPlan(path, rules);
        Assert.NotNull(Rowles.LeanCorpus.Index.IndexRecovery.RecoverLatestCommit(path, cleanupOrphans));
        return [.. Enumerable.Range(0, rules.Length).Select(plan.HitCount)];
    }
}
