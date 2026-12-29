using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index.Integration;

/// <summary>Removing the deletion files that no commit uses.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class DeletionFilePruningTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Fact(DisplayName = "Deletion files: more segments do not mean more reads of the kept commits")]
    public void Pruning_ReadsEachCommitOnce()
    {
        var few = CountReads(segments: 3);
        var many = CountReads(segments: 30);

        Assert.Equal(few.Commits, many.Commits);
        // Opening a segment to delete from it lists the folder. Removing the old files does not add to that.
        Assert.InRange(many.Lists, few.Lists, few.Lists + 27);
    }

    [Fact(DisplayName = "Deletion files: those of kept commits stay, and the others go")]
    public void Pruning_KeepsWhatCommitsNeed()
    {
        string path = Create("kept", segments: 4);
        var directory = new MMapDirectory(path);
        using (var writer = Open(directory))
        {
            for (int round = 0; round < 3; round++)
            {
                writer.DeleteDocuments(new TermQuery("number", round.ToString()));
                writer.Commit();
            }
        }

        // Two commits are kept, and each has one deletion file for every segment.
        Assert.Equal(8, Directory.GetFiles(path, "*.del").Length);
        string newest = Directory.GetFiles(path, "segments_*").MaxBy(static file => int.Parse(Path.GetExtension(file.Replace('_', '.'))[1..]))!;
        Assert.Equal(4 * 2, Count(directory));
        File.Delete(newest);
        Assert.Equal(4 * 3, Count(directory));
    }

    private static int Count(MMapDirectory directory)
    {
        using var searcher = new LeanCorpus.Search.Searcher.IndexSearcher(directory);
        return searcher.Search(new MatchAllDocsQuery(), 1).TotalHits;
    }

    private (int Commits, int Lists) CountReads(int segments)
    {
        string path = Create($"reads_{segments}", segments);
        using var writer = Open(new MMapDirectory(path));
        for (int round = 0; round < 2; round++)
        {
            writer.DeleteDocuments(new TermQuery("number", round.ToString()));
            writer.Commit();
        }

        writer.DeleteDocuments(new TermQuery("number", "2"));
        using var counter = new Counter(path);
        writer.Commit();
        return (counter.Commits, counter.Lists);
    }

    private string Create(string name, int segments)
    {
        string path = Path.Combine(fixture.Path, name);
        Directory.CreateDirectory(path);
        using var writer = Open(new MMapDirectory(path));
        for (int segment = 0; segment < segments; segment++)
        {
            for (int number = 0; number < 5; number++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("number", number.ToString()));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        return path;
    }

    private static IndexWriter Open(MMapDirectory directory) => new(directory, new IndexWriterConfig
    {
        DurableCommits = false,
        MergePolicy = NoMergePolicy.Instance,
        DeletionPolicy = new KeepLastNCommitsPolicy(2),
    });

    private sealed class Counter : IFileOperationObserver, IDisposable
    {
        private readonly IDisposable _registration;
        private int _commits;
        private int _lists;

        internal Counter(string path) => _registration = FileOperationInterception.Register(path, this);

        internal int Commits => _commits;

        internal int Lists => _lists;

        public IEnumerable<string> Enumerate(string path, IEnumerable<string> entries)
        {
            Interlocked.Increment(ref _lists);
            return entries;
        }

        public void Before(FileOperation operation, string path)
        {
            if (operation == FileOperation.Open && Path.GetFileName(path).StartsWith("segments_", StringComparison.Ordinal))
                Interlocked.Increment(ref _commits);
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
