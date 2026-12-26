using System.Text.Json;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Fault-injection tests that simulate crash windows during the deletion commit
/// sequence. Exercises the boundary cases around <c>.del</c> file writes, commit
/// metadata updates, and commit file renames to verify the index behaves correctly
/// or falls back gracefully under each scenario.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class FaultInjectionTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "ll-fi-");

    public FaultInjectionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_root);
    }

    #region Deletions after a failed commit

    /// <summary>
    /// After <see cref="IndexWriter.DeleteDocuments"/> and <see cref="IndexWriter.Commit"/>,
    /// reopening the index must not resurface the deleted document. Deletion state is
    /// now stored in the commit record while <c>.seg</c> remains immutable.
    /// </summary>
    [Fact(DisplayName = "Delete Commit: Reopen Document Remains Deleted")]
    public void DeleteCommit_Reopen_DocumentRemainsDeleted()
    {
        string path = SubDir("del-reopen");
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(MakeDoc("keep me"));
            writer.AddDocument(MakeDoc("delete me"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "delete"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, searcher.Search(new TermQuery("body", "keep"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "delete"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Stats.LiveDocCount);
    }

    [Fact(DisplayName = "Delete Commit: Failure Before Publication Preserves Previous Visibility")]
    public void DeleteCommit_FailureBeforePublication_PreservesPreviousVisibility()
    {
        string path = SubDir("del-prepublication-failure");
        var config = new IndexWriterConfig();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, config))
        {
            writer.AddDocument(MakeDoc("survivor"));
            writer.AddDocument(MakeDoc("target"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "target"));
            using var hooks = new WriterTestHooks(writer);
            hooks.CommitBeforePublication = commitPath =>
            {
                Assert.True(File.Exists(Path.Combine(path, "seg_0_gen_2.del")));
                Assert.Equal(Path.Combine(path, "segments_2"), commitPath);
                throw new IOException("injected before commit publication");
            };

            Assert.Throws<IOException>(writer.Commit);
            hooks.CommitBeforePublication = null;

            Assert.False(File.Exists(Path.Combine(path, "segments_2")));
            using (var publicationSearcher = new IndexSearcher(new MMapDirectory(path)))
            {
                Assert.Equal(1, publicationSearcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken).TotalHits);
                Assert.Equal(2, publicationSearcher.Stats.LiveDocCount);
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(0, searcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Stats.LiveDocCount);
    }

    [Fact(DisplayName = "Delete Commit: Searcher During Publication Window Sees Previous Visibility")]
    public void DeleteCommit_SearcherDuringPublicationWindow_SeesPreviousVisibility()
    {
        string path = SubDir("del-prepublication-searcher");
        var config = new IndexWriterConfig();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        writer.AddDocument(MakeDoc("survivor"));
        writer.AddDocument(MakeDoc("target"));
        writer.Commit();

        writer.DeleteDocuments(new TermQuery("body", "target"));
        long observedHits = -1;
        using var hooks = new WriterTestHooks(writer);
        hooks.CommitBeforePublication = _ =>
        {
            using var searcher = new IndexSearcher(new MMapDirectory(path));
            observedHits = searcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken).TotalHits;
        };

        writer.Commit();

        Assert.Equal(1, observedHits);
        hooks.CommitBeforePublication = null;
    }

    /// <summary>
    /// After three successive deletion commits, all deleted documents must remain
    /// absent on reopen. Verifies that gen-versioned <c>.del</c> files do not
    /// shadow each other and the selected commit points to the latest generation.
    /// </summary>
    [Fact(DisplayName = "Multiple Delete Commits: All Deleted Documents Absent On Reopen")]
    public void MultipleDeleteCommits_AllDeletedDocumentsAbsentOnReopen()
    {
        string path = SubDir("del-multi-gen");
        // Use single-word unique tokens so TermQuery("body", token) does an exact
        // term match. Multi-word values like "doc 1" tokenise into two tokens and
        // would never be found in the term dictionary as a single entry.
        var words = new[] { "zero", "one", "two", "three", "four" };
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            foreach (var word in words)
                writer.AddDocument(MakeDoc(word));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "one"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "three"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "two"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(0, searcher.Search(new TermQuery("body", "one"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "two"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "three"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "zero"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "four"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(2, searcher.Stats.LiveDocCount);
    }

    /// <summary>
    /// Verifies the Writer Reopen: After Versioned Delete Commit Preserves Live Doc Count scenario.
    /// </summary>
    [Fact(DisplayName = "Writer Reopen: After Versioned Delete Commit Preserves Live Doc Count")]
    public void WriterReopen_AfterVersionedDeleteCommit_PreservesLiveDocCount()
    {
        string path = SubDir("del-writer-reopen-live-count");
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(MakeDoc("alpha"));
            writer.AddDocument(MakeDoc("beta"));
            writer.AddDocument(MakeDoc("gamma"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "beta"));
            writer.Commit();
        }

        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(2, searcher.Stats.LiveDocCount);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "beta"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    #endregion

    #region Crash window: .del present but .seg referencing stale del generation

    /// <summary>
    /// Simulates a crash that occurred after the <c>.del</c> file was written
    /// but before the <c>.seg</c> file was updated with the new <c>DelGeneration</c>.
    /// This is the exact state that existed before the F2/N3 fix was applied.
    /// The expected observable: on recovery the document reappears as live (because
    /// the <c>.seg</c> still has <c>DelGeneration = null</c> and the gen-versioned
    /// <c>.del</c> path is never probed).
    /// </summary>
    [Fact(DisplayName = "Simulated Crash: Del Written Seg Not Updated Document Reappears As Live")]
    public void SimulatedCrash_DelWritten_SegNotUpdated_DocumentReappearsAsLive()
    {
        string path = SubDir("crash-del-before-seg");

        // Step 1: write a clean commit.
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(MakeDoc("survivor"));
            writer.AddDocument(MakeDoc("target"));
            writer.Commit();
        }

        // Step 2: simulate what happens when the .del file is written but the .seg is NOT
        // updated (pre-F2/N3 state). Find the single segment and its ID.
        var segFile = Directory.GetFiles(path, "seg_*.seg").Single();
        var segInfo = SegmentInfo.ReadFrom(segFile);

        // Manually write a _gen_1.del file that marks doc 1 (target) as deleted.
        var liveDocs = new LiveDocs(segInfo.DocCount);
        liveDocs.Delete(1);
        string delPath = Path.Combine(path, segInfo.SegmentId + "_gen_1.del");
        LiveDocs.Serialise(delPath, liveDocs);

        // Do NOT update the .seg file - simulating the crash window.
        // segInfo.DelGeneration remains null; the .seg on disk is unchanged.

        // Step 3: open the searcher. Since .seg has no DelGeneration, neither the
        // versioned nor the legacy unversioned .del path is found, so the document
        // is treated as live. This is the expected degraded-but-safe crash recovery.
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(2, searcher.Stats.LiveDocCount);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    #endregion

    #region Crash window: .seg updated, .del missing

    /// <summary>
    /// Simulates a scenario where the <c>.seg</c> file references a
    /// <c>DelGeneration</c> whose <c>.del</c> file was subsequently deleted.
    /// Opening the index must fail rather than treating deleted documents as live.
    /// </summary>
    [Fact(DisplayName = "Simulated Crash: Seg References Missing Del Generation Fails Closed")]
    public void SimulatedCrash_SegReferencesDelGen_DelFileMissing_FailsClosed()
    {
        string path = SubDir("crash-seg-del-missing");

        // Step 1: create a valid deletion commit.
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(MakeDoc("survivor"));
            writer.AddDocument(MakeDoc("target"));
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("body", "target"));
            writer.Commit();
        }

        // Verify deletion is applied before we corrupt state.
        using (var preSearcher = new IndexSearcher(new MMapDirectory(path)))
        {
            Assert.Equal(0, preSearcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken).TotalHits);
        }

        // Step 2: delete the .del file to simulate post-write loss.
        var delFiles = Directory.GetFiles(path, "*.del");
        Assert.NotEmpty(delFiles);
        foreach (var f in delFiles) File.Delete(f);

        // The deletion generation named by segment metadata is required state.
        // Recovery must reject the index instead of resurrecting "target".
        Assert.Throws<InvalidDataException>(() => new IndexSearcher(new MMapDirectory(path)));
    }

    #endregion

    #region Crash window: truncated .del file

    /// <summary>
    /// Simulates a crash that truncated the <c>.del</c> file mid-write.
    /// The index must fail to open rather than silently producing incorrect results.
    /// A truncated file hits end-of-stream before the CRC check, so the exception
    /// may be <see cref="InvalidDataException"/> (bad CRC) or
    /// <see cref="EndOfStreamException"/> (truncated before CRC), both of which
    /// derive from <see cref="IOException"/>.
    /// </summary>
    [Fact(DisplayName = "Corrupt Del File: Recovery Rejects Commit On Open")]
    public void CorruptDelFile_RecoveryRejectsCommitOnOpen()
    {
        string path = SubDir("crash-corrupt-del");

        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(MakeDoc("alpha"));
            writer.AddDocument(MakeDoc("beta"));
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("body", "beta"));
            writer.Commit();
        }

        // Truncate the .del file to zero bytes (simulates a torn write).
        var delFiles = Directory.GetFiles(path, "*.del");
        Assert.NotEmpty(delFiles);
        File.WriteAllBytes(delFiles[0], []);

        // Recovery validates every recognised codec file before accepting a commit.
        using var directory = new MMapDirectory(path);
        Assert.Throws<InvalidDataException>(() => new IndexSearcher(directory));
    }

    #endregion

    #region Crash window: partial commit rename (temp file exists, final file absent)

    /// <summary>
    /// Verifies that a <c>segments_N.tmp</c> file left by an interrupted commit
    /// rename is ignored during recovery. The searcher falls back to the previous
    /// committed generation.
    /// </summary>
    [Fact(DisplayName = "Partial Commit Rename: Tmp File Present Falls Back To Previous Generation")]
    public void PartialCommitRename_TmpFilePresent_FallsBackToPreviousGeneration()
    {
        string path = SubDir("crash-partial-rename");

        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(MakeDoc("committed"));
            writer.Commit();
        }

        // Plant a partial commit file (segments_2.tmp without the rename completing).
        File.WriteAllText(Path.Combine(path, "segments_2.tmp"), "{\"Segments\":[\"seg_99\"],\"Generation\":2}");

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(1, searcher.Search(new TermQuery("body", "committed"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    #endregion

    #region Durable mode: fsync errors propagate

    /// <summary>
    /// Verifies that durable mode is the default and that a normal commit cycle with
    /// durable commits ON survives a writer restart with all documents intact.
    /// This is the "fail closed" contract: data written in durable mode must be
    /// readable after a process restart.
    /// </summary>
    [Fact(DisplayName = "Durable Commit: Data Survives Writer Restart")]
    public void DurableCommit_DataSurvivesWriterRestart()
    {
        string path = SubDir("durable-restart");

        var config = new IndexWriterConfig { DurableCommits = true };
        using (var writer = new IndexWriter(new MMapDirectory(path), config))
        {
            for (int i = 0; i < 5; i++)
                writer.AddDocument(MakeDoc($"doc {i}"));
            writer.Commit();
        }

        // Writer disposed. Reopen fresh.
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        for (int i = 0; i < 5; i++)
            Assert.Equal(1, searcher.Search(new TermQuery("body", $"{i}"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    #endregion

    #region Del file present before any deletion

    /// <summary>
    /// A legacy unversioned <c>.del</c> file with matching segment metadata must
    /// still be loaded by <see cref="SegmentReader"/> during recovery.
    /// </summary>
    [Fact(DisplayName = "Legacy Unversioned Del File: Loaded By Segment Reader")]
    public void LegacyUnversionedDelFile_LoadedBySegmentReader()
    {
        string path = SubDir("legacy-del");
        var mmap = new MMapDirectory(path);

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig()))
        {
            writer.AddDocument(MakeDoc("live one"));
            writer.AddDocument(MakeDoc("live two"));
            writer.AddDocument(MakeDoc("marked dead"));
            writer.Commit();
        }

        // Manually write a legacy (unversioned) .del file for the segment.
        var segInfo = Directory.GetFiles(path, "seg_*.seg")
            .Select(SegmentInfo.ReadFrom)
            .Single();

        var liveDocs = new LiveDocs(segInfo.DocCount);
        liveDocs.Delete(2); // doc index 2 = "marked dead"
        LiveDocs.Serialise(Path.Combine(path, segInfo.SegmentId + ".del"), liveDocs);
        segInfo.LiveDocCount = liveDocs.LiveCount;
        segInfo.WriteTo(Path.Combine(path, segInfo.SegmentId + ".seg"));

        // Remove the new state field so this fixture remains a genuine legacy commit.
        string commitPath = Path.Combine(path, "segments_1");
        var commitData = JsonSerializer.Deserialize(
            CommitFileFormat.ReadJson(commitPath),
            LeanCorpusJsonContext.Default.CommitData)
            ?? throw new InvalidDataException("The fixture commit could not be read.");
        commitData.SegmentStates = null;
        string legacyJson = JsonSerializer.Serialize(commitData, LeanCorpusJsonContext.Default.CommitData);
        File.WriteAllText(commitPath, CommitFileFormat.Wrap(legacyJson));

        // The SegmentReader falls back to the unversioned path when DelGeneration is null.
        using var searcher = new IndexSearcher(new MMapDirectory(path));

        // Doc 2 is filtered out by the del bitset; both remaining docs are searchable.
        Assert.Equal(0, searcher.Search(new TermQuery("body", "dead"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(2, searcher.Search(new TermQuery("body", "live"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    #endregion

    #region Helpers

    private string SubDir(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static LeanDocument MakeDoc(string body)
    {
        var d = new LeanDocument();
        d.Add(new TextField("body", body));
        return d;
    }

    #endregion
}
