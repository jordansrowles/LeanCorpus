using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// An update deletes the old version of a document and adds the new one. Whatever happens to a commit in between, both
/// parts take effect or neither does.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class UpdateAtomicityTests : IDisposable
{
    private readonly TestDirectoryFixture _fixture = new();
    private int _indexes;

    public void Dispose() => _fixture.Dispose();

    #region Rollback

    public static TheoryData<string, string> UpdatesAndFlushes()
    {
        var data = new TheoryData<string, string>();
        foreach (string update in new[] { "term", "query", "batch" })
        {
            foreach (string flush in new[] { "none", "snapshot", "refresh", "full buffer", "import" })
                data.Add(update, flush);
        }
        return data;
    }

    [Theory(DisplayName = "Rollback: An update made after preparing keeps its new version")]
    [MemberData(nameof(UpdatesAndFlushes))]
    public void UpdateAfterPreparing_SurvivesRollback(string update, string flush)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = flush == "full buffer" ? 1 : 1_000, IndexingConcurrency = 1 });
        writer.AddDocument(Book("a", 1));
        writer.AddDocument(Book("b", 1));
        writer.Commit();

        writer.AddDocument(Book("staged", 1));
        writer.PrepareCommit();
        switch (update)
        {
            case "term": writer.UpdateDocument("id", "a", Book("a", 2)); break;
            case "query": writer.UpdateDocuments(new PrefixQuery("id", "a"), Book("a", 2)); break;
            default: writer.UpdateDocuments("id", [("a", Book("a", 2))]); break;
        }

        string imported = "";
        switch (flush)
        {
            case "snapshot": writer.ReleaseSnapshot(writer.CreateSnapshot()); break;
            case "refresh": _ = writer.GetNrtSegments(); break;
            case "import":
                writer.AddIndexes(NewIndex("a", "imported"));
                imported = " a1 imported1";
                break;
        }

        writer.Rollback();
        Assert.Equal("a1 b1", Visible(path));
        writer.Commit();
        Assert.Equal(Sorted("a2 b1" + imported), Visible(path));
    }

    [Fact(DisplayName = "Rollback: Documents imported after a delete stay when the delete is applied again")]
    public void ImportAfterADelete_SurvivesRollback()
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(Book("a", 7));
        writer.Commit();
        writer.PrepareCommit();
        writer.DeleteDocuments(new TermQuery("id", "a"));
        // Applies the delete, so none is queued any more when the documents arrive.
        _ = writer.GetNrtSegments();
        writer.AddIndexes(NewIndex("a"));
        writer.Rollback();
        writer.Commit();
        Assert.Equal("a1", Visible(path));
    }

    [Fact(DisplayName = "Rollback: Random changes around prepared commits are never half applied")]
    public void RandomSchedules_ApplyWholeChanges()
    {
        for (int seed = 0; seed < 80; seed++)
        {
            var random = new Random(seed); // NOSONAR: S2245, repeatable test data, not security.
            string path = NewPath();
            using var directory = new MMapDirectory(path);
            using var writer = new IndexWriter(directory, new IndexWriterConfig
            {
                DurableCommits = false,
                UseCompoundFile = seed % 2 == 0,
                MaxBufferedDocs = seed % 3 == 0 ? 2 : 1_000,
                DeletionPolicy = new KeepLastNCommitsPolicy(1 + seed % 3),
            });
            writer.Commit();
            using var manager = new SearcherManager(directory);

            // Every version that is live, and the changes made since the last commit was prepared.
            var published = new List<string>();
            var working = new List<string>();
            var sincePrepared = new List<Action<List<string>>>();
            List<string>? prepared = null;
            var snapshots = new List<IndexSnapshot>();
            int version = 0;
            string log = $"seed {seed}:";

            for (int step = 0; step < 50; step++)
            {
                string id = ((char)('a' + random.Next(5))).ToString();
                int choice = random.Next(16);
                log += $" {choice}{id}";
                switch (choice)
                {
                    case 0:
                        version++;
                        writer.AddDocument(Book(id, version));
                        Change(Adds(id + version));
                        break;
                    case <= 3:
                        version++;
                        writer.UpdateDocument("id", id, Book(id, version));
                        Change(Removes(id) + Adds(id + version));
                        break;
                    case 4:
                        version++;
                        writer.UpdateDocuments(new PrefixQuery("id", id), Book(id, version));
                        Change(Removes(id) + Adds(id + version));
                        break;
                    case 5:
                        writer.DeleteDocuments(new TermQuery("id", id));
                        Change(Removes(id));
                        break;
                    case 6:
                        writer.AddIndexes(NewIndex(id));
                        Change(Adds(id + "1"));
                        break;
                    case 7:
                        snapshots.Add(writer.CreateSnapshot());
                        break;
                    case 8 when snapshots.Count > 0:
                        writer.ReleaseSnapshot(snapshots[0]);
                        snapshots.RemoveAt(0);
                        break;
                    case 9 or 10:
                        using (var searcher = new IndexSearcher(directory, writer.GetNrtSegments()))
                            Assert.Equal((log, Sorted(working)), (log, Visible(searcher)));
                        break;
                    case 11 or 12:
                        writer.PrepareCommit();
                        prepared = [.. working];
                        sincePrepared.Clear();
                        break;
                    case 13:
                        writer.Rollback();
                        if (prepared is null)
                            break;
                        prepared = null;
                        working = [.. published];
                        sincePrepared.ForEach(change => change(working));
                        break;
                    default:
                        writer.Commit();
                        published = prepared ?? [.. working];
                        prepared = null;
                        break;
                }

                Assert.Equal((log, Sorted(published)), (log, Visible(path)));
                manager.MaybeRefresh();
                Assert.Equal((log, Sorted(published)), (log, manager.UsingSearcher(Visible)));
            }

            void Change(Action<List<string>> change)
            {
                change(working);
                sincePrepared.Add(change);
            }
        }

        static Action<List<string>> Adds(string version) => versions => versions.Add(version);
        static Action<List<string>> Removes(string id) => versions => versions.RemoveAll(version => version[..1] == id);
    }

    #endregion

    #region Refused and failed updates

    [Theory(DisplayName = "Updates: A refused replacement deletes nothing, even while a commit waits")]
    [InlineData("term")]
    [InlineData("query")]
    [InlineData("batch")]
    public void RefusedReplacement_DeletesNothing(string update)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Book("a", 1, dimension: 3));
            writer.AddDocument(Book("a", 2, dimension: 3));
            writer.Commit();

            Assert.Null(WhileCommitWaits(writer, () => Assert.Throws<ArgumentException>(() => Update(Book("a", 3, dimension: 4)))));
            Assert.Equal("a1 a2", Visible(path));

            // Nothing was changed, so the writer can go on.
            Update(Book("a", 4, dimension: 3));
            writer.Commit();

            void Update(LeanDocument replacement)
            {
                switch (update)
                {
                    case "term": writer.UpdateDocument("id", "a", replacement); break;
                    case "query": writer.UpdateDocuments(new PrefixQuery("id", "a"), replacement); break;
                    default: writer.UpdateDocuments("id", [("a", replacement)]); break;
                }
            }
        }

        Assert.Equal("a4", Visible(path));
    }

    [Fact(DisplayName = "Updates: A field that no document can have is refused before anything changes")]
    public void ImpossibleField_IsRefused()
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { SoftDeletesEnabled = true });
        writer.AddDocument(Book("a\0b", 1));
        writer.AddDocument(Book("c", 1));
        writer.Commit();

        // Joined to its text, the first of these is the term "a\0b" of the field "id".
        foreach (var (field, term) in new[] { ("id\0a", "b"), ("", "c"), ("i\nd", "c"), (null!, "c"), ("id", null!) })
        {
            if (field is not null && term is not null)
            {
                Assert.Throws<ArgumentException>(() => writer.DeleteDocuments(new TermQuery(field, term)));
                Assert.Throws<ArgumentException>(() => writer.DeleteDocuments((Query)new TermQuery(field, term)));
                Assert.Throws<ArgumentException>(() => writer.SoftDeleteDocuments(new TermQuery(field, term)));
                Assert.Throws<ArgumentException>(() => writer.SoftDeleteDocuments((Query)new TermQuery(field, term)));
                Assert.Throws<ArgumentException>(() => writer.UpdateDocuments(new TermQuery(field, term), Book("x", 1)));
            }
            Assert.ThrowsAny<ArgumentException>(() => writer.UpdateDocument(field!, term!, Book("x", 1)));
            Assert.ThrowsAny<ArgumentException>(() => writer.UpdateDocuments(field!, [(term!, Book("x", 1))]));
        }

        writer.Commit();
        Assert.Equal("a\0b1 c1", Visible(path));
        writer.UpdateDocument("id", "a\0b", Book("a", 2));
        writer.Commit();
        Assert.Equal("a2 c1", Visible(path));
    }

    [Fact(DisplayName = "Updates: A batch whose list fails part-way deletes nothing")]
    public void BatchWhoseListFails_DeletesNothing()
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(Book("a", 1));
        writer.AddDocument(Book("b", 1));
        writer.Commit();

        // The list may be read once only, by index or by enumeration.
        var failure = Record.Exception(() => writer.UpdateDocuments("id", new FailingList([("a", Book("a", 2)), ("b", Book("b", 2))])));
        writer.AddDocument(Book("c", 1));
        writer.Commit();
        Assert.Equal(failure is null ? "a2 b2 c1" : "a1 b1 c1", Visible(path));
    }

    private sealed class FailingList(List<(string, LeanDocument)> updates) : IReadOnlyList<(string, LeanDocument)>
    {
        public (string, LeanDocument) this[int index] => updates[index];

        public int Count => updates.Count;

        public IEnumerator<(string, LeanDocument)> GetEnumerator()
        {
            yield return updates[0];
            throw new OperationCanceledException();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory(DisplayName = "Updates: A batch that is refused part-way keeps the old version from there on")]
    [InlineData(1, "a1 b1")]
    [InlineData(3, "a2 b1")]
    public void BatchRefusedPartWay_IsWholeForEachDocument(int failingReport, string expected)
    {
        string path = NewPath();
        var metrics = new FailingMetrics();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Metrics = metrics, IndexingConcurrency = 1 }))
        {
            writer.AddDocument(Book("a", 1));
            writer.AddDocument(Book("b", 1));
            writer.Commit();

            metrics.CallsUntilFailure = failingReport;
            Assert.IsType<OperationCanceledException>(Record.Exception(() => writer.UpdateDocuments("id", [("a", Book("a", 2)), ("b", Book("b", 2))])));
            writer.Commit();
        }

        Assert.Equal(expected, Visible(path));
    }

    [Fact(DisplayName = "Updates: A batch that stops the writer is never committed")]
    public void BatchThatStopsTheWriter_IsNotCommitted()
    {
        string path = NewPath();
        var metrics = new FailingMetrics();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Metrics = metrics, IndexingConcurrency = 1 }))
        {
            writer.AddDocument(Book("a", 1));
            writer.AddDocument(Book("b", 1));
            writer.Commit();

            // The second report comes after the first document was added.
            metrics.CallsUntilFailure = 2;
            Assert.IsType<OperationCanceledException>(Record.Exception(() => writer.UpdateDocuments("id", [("a", Book("a", 2)), ("b", Book("b", 2))])));
            Assert.NotNull(Record.Exception(writer.Commit));
        }

        Assert.Equal("a1 b1", Visible(path));
    }

    /// <summary>The writer reports its memory just before it adds a document, and again just after.</summary>
    private sealed class FailingMetrics : IMetricsCollector
    {
        internal int CallsUntilFailure { get; set; } = int.MaxValue;

        public void RecordWriterMemory(long activeBytes, long flushingBytes, long deleteBytes)
        {
            if (--CallsUntilFailure == 0)
                throw new OperationCanceledException();
        }

        public void RecordSearchLatency(TimeSpan elapsed) { }
        public void RecordCacheHit() { }
        public void RecordCacheMiss() { }
        public void RecordFlush(TimeSpan elapsed) { }
        public void RecordMerge(TimeSpan elapsed, int segmentsMerged) { }
        public void RecordCommit(TimeSpan elapsed) { }
        public MetricsSnapshot GetSnapshot() => NullMetricsCollector.Instance.GetSnapshot();
    }

    [Theory(DisplayName = "Updates: When the new version cannot be written, a commit that was waiting keeps the old one")]
    [InlineData("commit")]
    [InlineData("prepare")]
    [InlineData("compact")]
    [InlineData("merge")]
    [InlineData("refresh")]
    [InlineData("snapshot")]
    public void FailedFlush_IsNotCommittedByAWaitingOperation(string operation)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Book("a", 1));
            writer.Commit();
            writer.AddDocument(Book("b", 1));
            writer.Commit();
            using var hooks = new WriterTestHooks(writer) { PhysicalFlushStarted = () => throw new IOException("The disk is full.") };

            var failure = WhileCommitWaits(writer, () =>
            {
                writer.UpdateDocument("id", "a", Book("a", 2));
                DwptManager.FlushDwptPool(writer);
                Assert.Throws<IOException>(() => DwptManager.WaitForPendingFlushes(writer));
            }, operation);
            Assert.IsType<IOException>(failure);
            Assert.Equal("a1 b1", Visible(path));
        }

        Assert.Equal("a1 b1", Visible(path));
    }

    /// <summary>
    /// Runs <paramref name="action"/> with an operation of another thread already admitted and waiting for the writer,
    /// and returns what that operation threw.
    /// </summary>
    private static Exception? WhileCommitWaits(IndexWriter writer, Action action, string operation = "commit")
    {
        Exception? failure = null;
        var thread = new Thread(() => failure = Record.Exception(() =>
        {
            switch (operation)
            {
                case "commit": writer.Commit(); break;
                case "prepare": writer.PrepareCommit(); break;
                case "compact": writer.Compact(); break;
                case "refresh": _ = writer.GetNrtSegments(); break;
                case "snapshot": writer.CreateSnapshot(); break;
                default: writer.ForceMerge(1); break;
            }
        }));
        lock (writer.WriteLock)
        {
            thread.Start();
            // Most take the merge lock first, so once that is taken they wait for the lock held here.
            Assert.True(SpinWait.SpinUntil(() =>
            {
                if (operation is "refresh" or "snapshot")
                    return thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin);
                if (!writer.CommitLock.TryEnter())
                    return true;
                writer.CommitLock.Exit();
                Thread.Sleep(1);
                return false;
            }, TimeSpan.FromSeconds(30)));
            action();
        }

        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        return failure;
    }

    #endregion

    #region Helpers

    private string NewPath() => Path.Combine(_fixture.Path, $"index-{_indexes++}");

    /// <summary>A committed index with version 1 of each document.</summary>
    private MMapDirectory NewIndex(params string[] ids)
    {
        var directory = new MMapDirectory(NewPath());
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = false });
        foreach (string id in ids)
            writer.AddDocument(Book(id, 1));
        writer.Commit();
        return directory;
    }

    private static LeanDocument Book(string id, int version, int dimension = 0)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new StringField("version", id + version));
        if (dimension > 0)
            document.Add(new VectorField("vector", Enumerable.Repeat(1f, dimension).ToArray()));
        return document;
    }

    private static string Sorted(string versions) => Sorted(versions.Split(' '));

    private static string Sorted(IEnumerable<string> versions) => string.Join(' ', versions.Order(StringComparer.Ordinal));

    private static string Visible(string path)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        return Visible(searcher);
    }

    private static string Visible(IndexSearcher searcher)
        => Sorted(searcher.Search(new MatchAllDocsQuery(), 1_000, TestContext.Current.CancellationToken).ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["version"][0]));

    #endregion
}
