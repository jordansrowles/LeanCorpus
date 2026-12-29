using Rowles.LeanCorpus.Index.Inspection;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class LeanCorpusIndexHandleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OpenModesNeverCreateAnIndexByAccident()
    {
        string path = NewPath();
        try
        {
            Assert.Throws<DirectoryNotFoundException>(() => LeanCorpusIndexHandle.Open(path));
            Assert.Throws<ArgumentException>(() => LeanCorpusIndexHandle.Open(path, new() { Mode = LeanCorpusIndexOpenMode.ReadOnly, Creation = LeanCorpusIndexCreation.CreateNew }));
            Assert.Throws<InvalidDataException>(() => LeanCorpusIndexHandle.Open(path, new() { Mode = LeanCorpusIndexOpenMode.ReadOnly, Creation = LeanCorpusIndexCreation.OpenOrCreate }));
            Assert.False(Directory.Exists(path));

            Directory.CreateDirectory(path);
            Assert.Throws<InvalidDataException>(() => LeanCorpusIndexHandle.Open(path));
            Assert.False(LeanCorpusIndexHandle.Exists(path));

            // OpenDirectory opens an empty directory as an empty index and writes nothing until a commit.
            await using (LeanCorpusIndexHandle replica = LeanCorpusIndexHandle.Open(path, new() { Mode = LeanCorpusIndexOpenMode.ReadOnly, Creation = LeanCorpusIndexCreation.OpenDirectory }))
            {
                using SearcherLease empty = replica.AcquireSearcher();
                Assert.Equal(0, empty.Searcher.Search(new MatchAllDocsQuery(), 10, Ct).TotalHits);
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(path));
            Assert.Throws<DirectoryNotFoundException>(() => Open(path + "-missing", LeanCorpusIndexCreation.OpenDirectory));

            await using (LeanCorpusIndexHandle created = Open(path, LeanCorpusIndexCreation.CreateNew))
            {
                Assert.True(LeanCorpusIndexHandle.Exists(path));
                using SearcherLease empty = created.AcquireSearcher();
                Assert.Equal(0, empty.Searcher.Search(new MatchAllDocsQuery(), 10, Ct).TotalHits);
            }

            Assert.Throws<IOException>(() => Open(path, LeanCorpusIndexCreation.CreateNew));
            await using (LeanCorpusIndexHandle reopened = Open(path, LeanCorpusIndexCreation.OpenOrCreate))
                Assert.Equal(LeanCorpusIndexOpenMode.ReadWrite, reopened.Mode);
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task OperationsWriteCommitAndSearchThenCloseAllowsImmediateReopen()
    {
        string path = NewPath();
        try
        {
            Guid previous = Guid.Empty;
            for (int iteration = 0; iteration < 4; iteration++)
            {
                LeanCorpusIndexHandle index = Open(path, LeanCorpusIndexCreation.OpenOrCreate);
                Assert.NotEqual(previous, index.RuntimeId);
                previous = index.RuntimeId;
                using (LeanCorpusIndexOperation operation = index.EnterOperation())
                {
                    await operation.Writer.AddDocumentAsync(Document("handle"), Ct);
                    operation.Commit(refresh: true);
                    using SearcherLease lease = operation.AcquireSearcher();
                    Assert.Equal(iteration + 1, lease.Searcher.Search(new TermQuery("body", "handle"), 10, Ct).TotalHits);
                }

                LeanCorpusIndexDiagnostics open = index.GetDiagnostics();
                Assert.Equal(LeanCorpusIndexState.Open, open.State);
                Assert.Equal(LeanCorpusIndexHealth.Healthy, open.Health);
                Assert.True(open.WritesAllowed);
                Assert.Equal(0, open.ActiveOperations);

                await index.CloseAsync(Ct);
                LeanCorpusIndexDiagnostics closed = index.GetDiagnostics();
                Assert.Equal(LeanCorpusIndexState.Closed, closed.State);
                Assert.Null(closed.LastCloseFailure);
                Assert.Throws<ObjectDisposedException>(() => index.EnterOperation());
                using (File.Open(Path.Combine(path, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
            }
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task CloseWaitsForAdmittedOperationsWhichCanStillSearch()
    {
        string path = NewPath();
        LeanCorpusIndexHandle index = Open(path, LeanCorpusIndexCreation.CreateNew);
        try
        {
            index.Commit(refresh: true);
            LeanCorpusIndexOperation operation = index.EnterOperation();
            Task closing = index.CloseAsync(Ct).AsTask();
            Assert.False(await Finishes(closing));
            Assert.Equal(LeanCorpusIndexState.Quiescing, index.GetDiagnostics().State);
            Assert.Throws<ObjectDisposedException>(() => index.EnterOperation());
            Assert.Throws<ObjectDisposedException>(() => index.AcquireSearcher());

            using (SearcherLease lease = operation.AcquireSearcher())
                Assert.Equal(0, lease.Searcher.Search(new MatchAllDocsQuery(), 10, Ct).TotalHits);
            operation.Dispose();
            await closing;
            Assert.Equal(LeanCorpusIndexState.Closed, index.GetDiagnostics().State);
            Assert.Throws<ObjectDisposedException>(() => operation.Writer);
        }
        finally
        {
            await index.DisposeAsync();
            Directory.Delete(path, recursive: true);
        }
    }

    [Theory(DisplayName = "Index Handle: Closing waits for a searcher taken after closing began, whichever is released first")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseWaitsForASearcherTakenWhileClosing(bool operationFirst)
    {
        string path = NewPath();
        LeanCorpusIndexHandle index = Open(path, LeanCorpusIndexCreation.CreateNew);
        try
        {
            LeanCorpusIndexOperation operation = index.EnterOperation();
            await operation.Writer.AddDocumentAsync(Document("kept"), Ct);
            operation.Commit(refresh: true);
            Task closing = index.CloseAsync(Ct).AsTask();

            // The first searcher takes the count to zero again before the second is taken.
            operation.AcquireSearcher().Dispose();
            SearcherLease lease = operation.AcquireSearcher();
            if (operationFirst)
                operation.Dispose();
            else
                lease.Dispose();
            Assert.False(await Finishes(closing));

            if (operationFirst)
            {
                Assert.Equal(1, lease.Searcher.Search(new TermQuery("body", "kept"), 10, Ct).TotalHits);
                lease.Dispose();
            }
            else
            {
                operation.Dispose();
            }
            await closing;
            Assert.Equal(LeanCorpusIndexState.Closed, index.GetDiagnostics().State);
            Assert.Throws<ObjectDisposedException>(() => operation.AcquireSearcher());
        }
        finally
        {
            await index.DisposeAsync();
            Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task ReadOnlyHandlesSearchWithoutAWriter()
    {
        string path = NewPath();
        try
        {
            await using (LeanCorpusIndexHandle writer = Open(path, LeanCorpusIndexCreation.CreateNew))
            using (LeanCorpusIndexOperation operation = writer.EnterOperation())
            {
                await operation.Writer.AddDocumentAsync(Document("read only"), Ct);
                operation.Commit();
            }

            await using LeanCorpusIndexHandle reader = LeanCorpusIndexHandle.Open(path, new() { Mode = LeanCorpusIndexOpenMode.ReadOnly });
            Assert.Equal(LeanCorpusIndexOpenMode.ReadOnly, reader.Mode);
            Assert.False(reader.GetDiagnostics().WritesAllowed);
            Assert.Throws<InvalidOperationException>(() => reader.Commit());
            using (LeanCorpusIndexOperation operation = reader.EnterOperation())
                Assert.Throws<InvalidOperationException>(() => operation.Writer);
            using SearcherLease lease = reader.AcquireSearcher();
            Assert.Equal(1, lease.Searcher.Search(new TermQuery("body", "read"), 10, Ct).TotalHits);
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task InspectorReadsTheHandlesOwnSnapshotAndHoldsItOpen()
    {
        string path = NewPath();
        LeanCorpusIndexHandle index = Open(path, LeanCorpusIndexCreation.CreateNew);
        try
        {
            using (LeanCorpusIndexOperation operation = index.EnterOperation())
            {
                await operation.Writer.AddDocumentAsync(Document("first inspected"), Ct);
                await operation.Writer.AddDocumentAsync(Document("second inspected"), Ct);
                operation.Commit();
            }

            IndexInspector inspector = index.OpenInspector();
            IndexInspectionOverview overview = inspector.Overview;
            Assert.Equal(2, overview.DocumentCount);
            Assert.Equal(index.Path, overview.DirectoryPath);
            Assert.Contains(inspector.GetTerms("body"), term => term.Term == "inspected");

            // A later commit does not change the snapshot the inspector reads.
            using (LeanCorpusIndexOperation operation = index.EnterOperation())
            {
                await operation.Writer.AddDocumentAsync(Document("third inspected"), Ct);
                operation.Commit(refresh: true);
            }
            Assert.Equal(2, inspector.Overview.DocumentCount);

            Task closing = index.CloseAsync(Ct).AsTask();
            Assert.False(await Finishes(closing));
            inspector.Dispose();
            await closing;
            Assert.Equal(LeanCorpusIndexState.Closed, index.GetDiagnostics().State);
        }
        finally
        {
            await index.DisposeAsync();
            Directory.Delete(path, recursive: true);
        }
    }

    private static void AssertLocked(Action open)
    {
        var error = Assert.ThrowsAny<Exception>(open);
        Assert.Contains("lock", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.IsType<WriteLockException>(error);
    }

    /// <summary>A close that waits for nothing takes a few milliseconds, so this gives it far longer.</summary>
    private static async Task<bool> Finishes(Task task)
        => await Task.WhenAny(task, Task.Delay(500, Ct)) == task;

    [Fact]
    public async Task FailedCreationAfterLosingTheWriterLockKeepsTheWinnersIndex()
    {
        string path = NewPath();
        LeanCorpusIndexHandle? winner = null;
        try
        {
            // Both openers see a missing directory; the competing one takes the writer lock and commits first.
            IndexDirectoryProbe.AfterCreate = created =>
            {
                IndexDirectoryProbe.AfterCreate = null;
                winner = Open(created, LeanCorpusIndexCreation.OpenOrCreate);
                using LeanCorpusIndexOperation operation = winner.EnterOperation();
                operation.Writer.AddDocument(Document("winner"));
                operation.Commit(refresh: true);
            };

            AssertLocked(() => Open(path, LeanCorpusIndexCreation.OpenOrCreate));

            Assert.NotNull(winner);
            Assert.True(LeanCorpusIndexHandle.Exists(path));
            using (LeanCorpusIndexOperation operation = winner.EnterOperation())
            {
                await operation.Writer.AddDocumentAsync(Document("winner"), Ct);
                operation.Commit(refresh: true);
                using SearcherLease lease = operation.AcquireSearcher();
                Assert.Equal(2, lease.Searcher.Search(new TermQuery("body", "winner"), 10, Ct).TotalHits);
            }
            AssertLocked(() => Open(path, LeanCorpusIndexCreation.OpenExisting));
        }
        finally
        {
            IndexDirectoryProbe.AfterCreate = null;
            if (winner is not null)
                await winner.DisposeAsync();
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Theory]
    [InlineData(LeanCorpusIndexCreation.OpenOrCreate)]
    [InlineData(LeanCorpusIndexCreation.CreateNew)]
    public async Task AnIndexCommittedBeforeTheWriterLockIsTakenIsNotTakenForANewOne(LeanCorpusIndexCreation creation)
    {
        string path = NewPath();
        try
        {
            // The competing opener commits and closes again before this call takes the writer lock.
            IndexDirectoryProbe.AfterCreate = created =>
            {
                IndexDirectoryProbe.AfterCreate = null;
                using var directory = new MMapDirectory(created);
                using var winner = new IndexWriter(directory, new IndexWriterConfig());
                winner.AddDocument(Document("winner"));
                winner.Commit();
            };
            IndexDirectoryProbe.BeforeFirstCommit = _ => throw new IOException("The first commit failed.");

            // There is no first commit to make, so only the caller who insisted on a new index is refused.
            if (creation == LeanCorpusIndexCreation.CreateNew)
                Assert.Contains("already contains", Assert.Throws<IOException>(() => Open(path, creation)).Message, StringComparison.Ordinal);
            else
                await Open(path, creation).DisposeAsync();

            await using LeanCorpusIndexHandle reopened = Open(path, LeanCorpusIndexCreation.OpenExisting);
            using LeanCorpusIndexOperation operation = reopened.EnterOperation();
            using SearcherLease lease = operation.AcquireSearcher();
            Assert.Equal(1, lease.Searcher.Search(new TermQuery("body", "winner"), 10, Ct).TotalHits);
        }
        finally
        {
            IndexDirectoryProbe.AfterCreate = null;
            IndexDirectoryProbe.BeforeFirstCommit = null;
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task AFailedFirstCommitLeavesAWriterThatArrivesAfterTheLockIsReleasedAlone()
    {
        string path = NewPath();
        IndexWriter? competitor = null;
        MMapDirectory? competitorDirectory = null;
        try
        {
            // This call creates the directory and holds the lock, then its first commit fails. Once it releases the
            // lock, a competing writer takes it before cleanup runs and has not committed yet.
            IndexDirectoryProbe.BeforeFirstCommit = _ => throw new IOException("The first commit failed.");
            IndexDirectoryProbe.AfterFailedCreationRelease = released =>
            {
                competitorDirectory = new MMapDirectory(released);
                competitor = new IndexWriter(competitorDirectory, new IndexWriterConfig { DurableCommits = false });
                competitor.AddDocument(Document("competitor"));
            };

            Assert.Throws<IOException>(() => Open(path, LeanCorpusIndexCreation.OpenOrCreate));

            Assert.NotNull(competitor);
            await competitor.CommitAsync(Ct);
            competitor.Dispose();
            competitor = null;
            await using LeanCorpusIndexHandle reopened = Open(path, LeanCorpusIndexCreation.OpenExisting);
            using LeanCorpusIndexOperation operation = reopened.EnterOperation();
            using SearcherLease lease = operation.AcquireSearcher();
            Assert.Equal(1, lease.Searcher.Search(new TermQuery("body", "competitor"), 10, Ct).TotalHits);
        }
        finally
        {
            IndexDirectoryProbe.BeforeFirstCommit = null;
            IndexDirectoryProbe.AfterFailedCreationRelease = null;
            competitor?.Dispose();
            competitorDirectory?.Dispose();
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public void AFailedFirstCommitWithNoCompetitorRemovesTheDirectoryItCreated()
    {
        string path = NewPath();
        try
        {
            IndexDirectoryProbe.BeforeFirstCommit = _ => throw new IOException("The first commit failed.");

            Assert.Throws<IOException>(() => Open(path, LeanCorpusIndexCreation.OpenOrCreate));

            Assert.False(Directory.Exists(path));
        }
        finally
        {
            IndexDirectoryProbe.BeforeFirstCommit = null;
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    private static LeanCorpusIndexHandle Open(string path, LeanCorpusIndexCreation creation) => LeanCorpusIndexHandle.Open(path, new()
    {
        Creation = creation,
        WriterConfig = new IndexWriterConfig { DurableCommits = false },
        SearcherConfig = new SearcherManagerConfig { RefreshInterval = TimeSpan.FromHours(1) },
    });

    private static string NewPath() => Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), "leancorpus-index-handle", Guid.NewGuid().ToString("N"));

    private static LeanDocument Document(string value)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", value));
        return document;
    }
}
