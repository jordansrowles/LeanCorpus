using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using static Rowles.LeanCorpus.Tests.Core.Index.NumberedDocuments;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>What a commit records about the index, and which files a commit, merge, release or close removes.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class CommitUpkeepTests : IDisposable
{
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "commit_upkeep_");

    public CommitUpkeepTests() => Directory.CreateDirectory(_path);

    [Fact(DisplayName = "Commit policy: A commit that a snapshot holds keeps its statistics too")]
    public void KeepLastNCommits_KeepsTheStatisticsOfAHeldCommit()
    {
        using var directory = new MMapDirectory(_path);
        using var writer = new IndexWriter(directory, Config(new KeepLastNCommitsPolicy(1)));
        AddAndCommit(writer, 0);
        var snapshot = writer.CreateSnapshot();
        AddAndCommit(writer, 1);
        AddAndCommit(writer, 2);
        Assert.True(Exists("segments_1") && Exists("stats_1.json"));

        writer.ReleaseSnapshot(snapshot);
        AddAndCommit(writer, 3);
        Assert.False(Exists("segments_1") || Exists("stats_1.json"));
    }

    [Fact(DisplayName = "Snapshot: Releasing it removes the deletions that only it used")]
    public void ReleaseSnapshot_RemovesItsDeletions()
    {
        using var directory = new MMapDirectory(_path);
        using var writer = new IndexWriter(directory, Config());
        AddAndCommit(writer, 0, 1, 2);
        // This deletion is written for the snapshot. No commit has it alone.
        Delete(writer, 0);
        var snapshot = writer.CreateSnapshot();
        Delete(writer, 1);
        writer.Commit();
        Assert.Equal(2, DeletionFiles().Length);

        writer.ReleaseSnapshot(snapshot);

        Assert.Single(DeletionFiles());
        Assert.Equal([2], Ids(_path));
    }

    [Fact(DisplayName = "Snapshots keep separate deletion generations of the same segment")]
    public void ReleaseSnapshot_KeepsTheOtherSnapshotsDeletions()
    {
        using var directory = new MMapDirectory(_path);
        using var writer = new IndexWriter(directory, Config());
        AddAndCommit(writer, 0, 1, 2, 3);
        Delete(writer, 0);
        var first = writer.CreateSnapshot();
        string firstFile = Assert.Single(DeletionFiles());
        Delete(writer, 1);
        var second = writer.CreateSnapshot();
        string secondFile = Assert.Single(DeletionFiles(), file => file != firstFile);

        DeleteAndCommit(writer, 2);
        Assert.Equal(3, DeletionFiles().Length);
        writer.ReleaseSnapshot(first);
        Assert.False(File.Exists(firstFile));
        Assert.True(File.Exists(secondFile));

        writer.ReleaseSnapshot(second);
        Assert.False(File.Exists(secondFile));
        Assert.Single(DeletionFiles());
        Assert.Equal([3], Ids(_path));
    }

    [Fact(DisplayName = "Force merge: Publishing deletions without a merge removes the earlier ones")]
    public void ForceMerge_WithNothingToMerge_RemovesEarlierDeletions()
    {
        using var directory = new MMapDirectory(_path);
        using var writer = new IndexWriter(directory, Config());
        AddAndCommit(writer, 0, 1, 2);
        AddAndCommit(writer, 3, 4, 5);
        DeleteAndCommit(writer, 0);
        string earlier = DeletionFiles().Single();
        Delete(writer, 1);

        Assert.Equal(0, writer.ForceMerge(2));

        Assert.NotEqual(earlier, DeletionFiles().Single());
        Assert.Equal([2, 3, 4, 5], Ids(_path));
    }

    [Fact(DisplayName = "Force merge: Around a snapshot, the merged segments go once it is released")]
    public void ForceMergeAroundASnapshot_RemovesItsSourcesAfterTheRelease()
    {
        using var directory = new MMapDirectory(_path);
        using var writer = new IndexWriter(directory, Config());
        AddAndCommit(writer, 0);
        var snapshot = writer.CreateSnapshot();
        AddAndCommit(writer, 1);
        AddAndCommit(writer, 2);
        Assert.Equal(2, writer.ForceMerge(2));
        writer.ReleaseSnapshot(snapshot);

        AddAndCommit(writer, 3);

        AssertOnlyCommittedSegments(writer);
        Assert.Equal([0, 1, 2, 3], Ids(_path));
    }

    [Theory(DisplayName = "Dispose: A merge that could not be published leaves no files, unless a snapshot holds them")]
    [InlineData("compact", false, false)]
    [InlineData("force", false, false)]
    [InlineData("force", false, true)]
    [InlineData("force", true, false)]
    public void Dispose_AfterAFailedPublication_RemovesTheMerge(string operation, bool aroundSnapshot, bool hold)
    {
        using var directory = new MMapDirectory(_path);
        string[] before;
        using (var writer = new IndexWriter(directory, Config()))
        {
            AddAndCommit(writer, 0);
            if (aroundSnapshot)
                writer.CreateSnapshot();
            before = Segments();
            Flush(writer, 1);
            Flush(writer, 2);
            using (var hooks = new WriterTestHooks(writer))
            {
                hooks.CommitBeforePublication = static _ => throw new IOException("injected publication failure");
                Assert.Throws<IOException>(() => operation == "compact" ? writer.Compact() : writer.ForceMerge(aroundSnapshot ? 2 : 1));
            }

            Assert.True(Segments().Length > before.Length);
            if (hold)
                before = [.. writer.CreateSnapshot().Segments.Select(static segment => segment.SegmentId).Union(before).Order(StringComparer.Ordinal)];
        }

        Assert.Equal(before, Segments());
        Assert.Equal([0], Ids(_path));

        static void Flush(IndexWriter writer, int number)
        {
            writer.AddDocument(NewDocument(number));
            writer.GetNrtSegments();
        }
    }

    [Fact(DisplayName = "Commit: Statistics that are missing for a segment are worked out again")]
    public void Commit_WorksOutMissingStatistics()
    {
        using var directory = new MMapDirectory(_path);
        using (var writer = new IndexWriter(directory, Config()))
            AddAndCommit(writer, 0, 1, 2);
        File.Delete(Directory.GetFiles(_path, "seg_*.stats.json").Single());

        using (var writer = new IndexWriter(directory, Config()))
            AddAndCommit(writer, 3);

        var statistics = IndexStats.TryLoadFrom(IndexStats.GetStatsPath(_path, 2));
        Assert.Equal(4, statistics?.TotalDocCount);
        Assert.Equal(2, Directory.GetFiles(_path, "seg_*.stats.json").Length);
    }

    [Fact(DisplayName = "Content token: Every way of publishing a change moves it, and nothing else does")]
    public void ContentToken_MovesWithEachPublishedChange()
    {
        using var directory = new MMapDirectory(_path);
        using var writer = new IndexWriter(directory, Config());
        long last = writer.CurrentContentToken;
        AddAndCommit(writer, 0);
        AssertMoved();
        AddAndCommit(writer, 1);
        AssertMoved();

        writer.AddDocument(NewDocument(2));
        writer.PrepareCommit();
        writer.Commit();
        AssertMoved();

        Assert.Equal(3, writer.ForceMerge(1));
        AssertMoved();
        AddAndCommit(writer, 3);
        AssertMoved();
        writer.Compact();
        AssertMoved();

        writer.ForceMerge(1);
        Assert.Equal(last, writer.CurrentContentToken);

        void AssertMoved()
        {
            Assert.True(writer.CurrentContentToken > last);
            last = writer.CurrentContentToken;
            Assert.Equal(last, IndexRecovery.RecoverLatestCommit(_path, cleanupOrphans: false)!.ContentToken);
        }
    }

    public void Dispose() => Directory.Delete(_path, recursive: true);

    private static IndexWriterConfig Config(IIndexDeletionPolicy? policy = null) => new()
    {
        MergePolicy = NoMergePolicy.Instance,
        UseCompoundFile = false,
        DeletionPolicy = policy ?? new KeepLatestCommitPolicy()
    };

    private static void AddAndCommit(IndexWriter writer, params int[] numbers)
    {
        foreach (int number in numbers)
            writer.AddDocument(NewDocument(number));
        writer.Commit();
    }

    private static void Delete(IndexWriter writer, int number)
        => writer.DeleteDocuments(new TermQuery("id", number.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)));

    private static void DeleteAndCommit(IndexWriter writer, int number)
    {
        Delete(writer, number);
        writer.Commit();
    }

    private bool Exists(string name) => File.Exists(Path.Combine(_path, name));

    private string[] DeletionFiles() => Directory.GetFiles(_path, "*.del");

    private string[] Segments()
        => [.. SegmentFileSet.FindSegmentIds(Directory.GetFiles(_path).Select(Path.GetFileName).OfType<string>()).Order(StringComparer.Ordinal)];

    private void AssertOnlyCommittedSegments(IndexWriter writer)
        => Assert.Equal(writer.CommittedSegments.Select(static segment => segment.SegmentId).Order(StringComparer.Ordinal), Segments());
}
