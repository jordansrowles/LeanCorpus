using System.Diagnostics;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// A searcher takes no lock, so a writer may publish a commit and delete the files of the one before it at any moment
/// while the searcher opens. It must open one of the commits, never an empty, broken or older index.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class OpenDuringCommitTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Fact(DisplayName = "Opening during a commit: A list of files that misses every commit is made again")]
    public void ListWithoutCommits_IsMadeAgain()
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Book(1));
            writer.Commit();
        }

        using (new Interference(path) { Listed = static (list, files) => list <= 2 ? [] : files })
        using (var searcher = new IndexSearcher(directory))
            Assert.Equal(1, searcher.Count(new MatchAllDocsQuery()));
        // A commit that was not yet published when the folder was listed is no commit either.
        using (new Interference(path) { Listed = (list, files) => list <= 2 ? [Path.Combine(path, "segments_2.pending")] : files })
        using (var manager = new SearcherManager(directory))
            Assert.Equal(1, manager.UsingSearcher(static searcher => searcher.Count(new MatchAllDocsQuery())));
        using (new Interference(path) { Listed = static (list, files) => list <= 2 ? [] : files })
            Assert.True(LeanCorpusIndexHandle.Exists(path));
        using (new Interference(path) { Listed = static (list, files) => list <= 2 ? [] : files })
        using (var handle = LeanCorpusIndexHandle.Open(path, new LeanCorpusIndexOpenOptions { Mode = LeanCorpusIndexOpenMode.ReadOnly, Creation = LeanCorpusIndexCreation.OpenExisting }))
            Assert.NotNull(handle);
        using (new Interference(path) { Listed = static (list, files) => list <= 2 ? [] : files })
            Assert.True(IndexValidator.Check(directory).IsHealthy);
    }

    [Fact(DisplayName = "Opening during a commit: A list that holds only an older kept commit does not open that one")]
    public void ListWithOnlyAnOlderCommit_OpensTheNewest()
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DeletionPolicy = new KeepFirstAndLatest() }))
        {
            for (int id = 1; id <= 3; id++)
            {
                writer.AddDocument(Book(id));
                writer.Commit();
            }
        }

        // The second commit was deleted, and the third published, between two moments of the first list.
        using (new Interference(path) { Listed = static (list, files) => list <= 1 ? files.Where(static file => Path.GetFileName(file) != "segments_3") : files })
        using (var searcher = new IndexSearcher(directory))
        {
            Assert.Equal(3, searcher.Count(new MatchAllDocsQuery()));
            Assert.False(searcher.OpenedCommit!.WasFallback);
        }
    }

    [Theory(DisplayName = "Opening during a commit: A commit replaced while it is read is not damage")]
    [InlineData(false, 1)]
    [InlineData(false, 5)]
    [InlineData(true, 1)]
    [InlineData(true, 5)]
    public void CommitReplacedWhileItIsRead_OpensTheNewOne(bool olderCommitKept, int times)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DeletionPolicy = olderCommitKept ? new KeepFirstAndLatest() : new KeepLatestCommitPolicy(),
        });
        writer.AddDocument(Book(1));
        writer.Commit();
        writer.AddDocument(Book(2));
        writer.Commit();

        int documents = 2;
        using var interference = new Interference(path)
        {
            BeforeOpening = file =>
            {
                if (documents >= 2 + times || Path.GetFileName(file) != $"segments_{writer.CurrentCommitGeneration}")
                    return;
                writer.AddDocument(Book(++documents));
                writer.Commit();
            },
        };
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(2 + times, documents);
        Assert.Equal(documents, searcher.Count(new MatchAllDocsQuery()));
        Assert.False(searcher.OpenedCommit!.WasFallback);
    }

    [Theory(DisplayName = "Opening during a commit: Files merged away after the commit was read are looked for in the new one")]
    [InlineData(1)]
    [InlineData(6)]
    public void FilesMergedAwayAfterReading_OpensTheNewCommit(int times)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(Book(1));
        writer.Commit();

        int documents = 1;
        int thread = Environment.CurrentManagedThreadId;
        // A commit has just been read and found whole, and none of its files are open yet.
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == LeanCorpusActivitySource.Source.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName != LeanCorpusActivitySource.Recovery || Environment.CurrentManagedThreadId != thread || documents > times)
                    return;
                writer.AddDocument(Book(++documents));
                writer.ForceMerge(1);
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1 + times, documents);
        Assert.Equal(documents, searcher.Count(new MatchAllDocsQuery()));
    }

    [Theory(DisplayName = "Closing a searcher during a commit: The files it was the last to use do not fail the merge")]
    [InlineData(false)]
    [InlineData(true)]
    public void SearcherClosedWhileAMergeStarts_DoesNotFailTheCommit(bool prepared)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        var policy = new FirstTwoSegments();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = policy });
        writer.AddDocument(Book(1));
        writer.AddDocument(Book(2));
        writer.Commit();
        writer.DeleteDocuments(new TermQuery("id", "1"));
        writer.Commit();
        var searcher = new IndexSearcher(directory);
        string[] used = Directory.GetFiles(path, "seg_0*");
        writer.DeleteDocuments(new TermQuery("id", "2"));
        writer.AddDocument(Book(3));
        writer.AddDocument(Book(4));
        writer.Commit();
        writer.AddDocument(Book(5));
        policy.Enabled = true;

        bool closed = false;
        using (new Interference(path)
        {
            Listed = (_, files) =>
            {
                string[] listed = [.. files];
                // The writer lists the files of the segments next after it has chosen them.
                if (!closed && policy.Chosen)
                {
                    closed = true;
                    Assert.Empty(used.Except(listed));
                    searcher.Dispose();
                    Assert.Contains(used, static file => !File.Exists(file));
                }
                return listed;
            },
        })
        {
            if (prepared)
                writer.PrepareCommit();
            writer.Commit();
        }

        Assert.True(closed);
        writer.WaitForMerges();
        writer.Commit();
        using var latest = new IndexSearcher(directory);
        Assert.Equal(3, latest.Count(new MatchAllDocsQuery()));
    }

    private sealed class FirstTwoSegments : IMergePolicy
    {
        internal bool Enabled { get; set; }

        internal bool Chosen { get; private set; }

        public IReadOnlyList<SegmentInfo> FindMerges(IReadOnlyList<SegmentInfo> segments, IReadOnlySet<string> protectedSegmentIds)
        {
            var free = segments.Where(segment => !protectedSegmentIds.Contains(segment.SegmentId)).Take(2).ToArray();
            Chosen = Enabled && free.Length == 2;
            return Chosen ? free : [];
        }
    }

    /// <summary>Keeps an old commit without the ones after it, as a policy that keeps a daily commit does.</summary>
    private sealed class KeepFirstAndLatest : IIndexDeletionPolicy
    {
        public void OnCommit(string directoryPath, int currentGeneration)
        {
            for (int generation = 2; generation < currentGeneration; generation++)
                File.Delete(Path.Combine(directoryPath, $"segments_{generation}"));
        }
    }

    private string NewPath()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static LeanDocument Book(int number)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", $"{number}", stored: true));
        return document;
    }

    /// <summary>Does something else to an index at chosen moments while it is being opened.</summary>
    private sealed class Interference : IFileOperationObserver, IDisposable
    {
        private readonly IDisposable _registration;
        private int _lists;
        private bool _busy;

        internal Interference(string path) => _registration = FileOperationInterception.Register(path, this);

        /// <summary>Changes a list of files, given which list of the folder it is.</summary>
        internal Func<int, IEnumerable<string>, IEnumerable<string>>? Listed { get; init; }

        internal Action<string>? BeforeOpening { get; init; }

        public IEnumerable<string> Enumerate(string path, IEnumerable<string> entries)
            => Listed is null ? entries : Listed(++_lists, entries);

        public void Before(FileOperation operation, string path)
        {
            // The action opens files itself, which must not start it again.
            if (operation != FileOperation.Open || _busy)
                return;
            _busy = true;
            try { BeforeOpening?.Invoke(path); }
            finally { _busy = false; }
        }

        public void Completed(FileOperation operation, string path, string? source = null)
        {
        }

        public void ReportFailure(Exception exception)
        {
        }

        public Stream Wrap(string path, FileStream stream) => stream;

        public void Dispose() => _registration.Dispose();
    }
}
