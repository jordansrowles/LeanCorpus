using System.Collections;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>Documents that must not appear, disappear or be replaced without the caller asking for it.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class LostDocumentTests : IDisposable
{
    private readonly TestDirectoryFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    #region Failed blocks

    [Theory(DisplayName = "Blocks: A commit or snapshot waiting for a block that fails does not publish its children")]
    [InlineData("commit")]
    [InlineData("prepare")]
    [InlineData("view")]
    public async Task FailedBlock_IsNotPublishedByAWaitingCommit(string way)
    {
        using var directory = new MMapDirectory(_fixture.Path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { IndexingConcurrency = 1 });
        writer.AddDocument(Book("kept"));
        writer.Commit();
        Task? waiting = null;
        var block = new FailingBlock(Book("child"), Book("parent"), () =>
        {
            // The checks before the block is added read it too.
            if (waiting is not null || writer.DwptPool![0].DocCount != 1)
                return;
            // On its own thread: the pool can be busy with other tests for longer than the wait below.
            waiting = Task.Factory.StartNew(() =>
            {
                if (way == "commit")
                    writer.Commit();
                else if (way == "prepare")
                    writer.PrepareCommit();
                else
                    writer.GetNrtSegments();
            }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(SpinWait.SpinUntil(() => IsWriteLockHeld(writer), TimeSpan.FromSeconds(10)));
            Thread.Sleep(50);
            throw new IOException("The parent is unavailable.");
        });

        Assert.Throws<IOException>(() => writer.AddDocumentBlock(block));
        Assert.NotNull(await Record.ExceptionAsync(() => waiting!));

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Stats.LiveDocCount);
    }

    private static bool IsWriteLockHeld(IndexWriter writer)
    {
        if (!writer.WriteLock.TryEnter())
            return true;
        writer.WriteLock.Exit();
        return false;
    }

    private sealed class FailingBlock(LeanDocument child, LeanDocument parent, Action beforeParent) : IReadOnlyList<LeanDocument>
    {
        public int Count => 2;

        public LeanDocument this[int index]
        {
            get
            {
                if (index == 0)
                    return child;
                beforeParent();
                return parent;
            }
        }

        public IEnumerator<LeanDocument> GetEnumerator()
        {
            yield return this[0];
            yield return this[1];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    #endregion

    #region Soft deletes

    [Theory(DisplayName = "Soft deletes: Opening without soft deletes does not end their retention")]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(0.001, false)]
    [InlineData(0.001, true)]
    public void DisabledSoftDeletes_KeepWhatIsRetained(double retention, bool compact)
    {
        using var directory = new MMapDirectory(_fixture.Path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { SoftDeletesEnabled = true, MergePolicy = NoMergePolicy.Instance }))
        {
            writer.AddDocumentBlock([Book("child"), Book("parent")]);
            writer.AddDocument(Book("alone"));
            writer.Commit();
            writer.AddDocument(Book("other"));
            writer.SoftDeleteDocuments(new TermQuery("id", "parent"));
            writer.SoftDeleteDocuments(new TermQuery("id", "alone"));
            writer.Commit();
        }

        SoftDeleteTiming.WaitForMillisecondRetention();
        using (var reopened = new IndexWriter(directory, new IndexWriterConfig { SoftDeletesEnabled = false, SoftDeleteRetentionSeconds = retention }))
        {
            if (compact)
                reopened.Compact();
            else
                reopened.ForceMerge(1);
            Assert.Equal(4, reopened.GetNrtSegments().Sum(static segment => segment.DocCount));
            using var searcher = new IndexSearcher(directory);
            Assert.Equal(1, searcher.Count(new TermQuery("id", "child")));
            Assert.Equal(0, searcher.Count(new TermQuery("id", "alone")));
        }

        // Turning them on again applies the retention that is then configured.
        using var enabled = new IndexWriter(directory, new IndexWriterConfig { SoftDeletesEnabled = true, SoftDeleteRetentionSeconds = 0.001 });
        enabled.Compact();
        Assert.Equal(1, enabled.GetNrtSegments().Sum(static segment => segment.DocCount));
    }

    [Theory(DisplayName = "Soft deletes: A retention that is not a positive number is refused")]
    [InlineData(double.NaN)]
    [InlineData(0)]
    [InlineData(-1)]
    public void InvalidRetention_IsRefused(double retention)
    {
        using var directory = new MMapDirectory(_fixture.Path);
        Assert.Throws<ArgumentException>(() => new IndexWriter(directory, new IndexWriterConfig { SoftDeletesEnabled = true, SoftDeleteRetentionSeconds = retention }));
    }

    #endregion

    #region Malformed text

    [Theory(DisplayName = "Deletes: Text that cannot be encoded is refused, and does not delete the replacement character")]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    [InlineData(0x61, 0xDC00, 0xD800, 0x62)]
    public void MalformedDeletes_AreRefused(params int[] characters)
    {
        // Text in an attribute is stored as UTF-8, which would already have replaced these.
        string malformed = string.Concat(characters.Select(static character => (char)character));
        using var directory = new MMapDirectory(_fixture.Path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { SoftDeletesEnabled = true });
        string replaced = System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(malformed));
        writer.AddDocument(Book(replaced));
        writer.AddDocument(Book("\U0001F600"));
        writer.Commit();
        var query = new TermQuery("id", malformed);

        Assert.Throws<ArgumentException>(() => writer.DeleteDocuments(query));
        Assert.Throws<ArgumentException>(() => writer.DeleteDocuments((Query)query));
        Assert.Throws<ArgumentException>(() => writer.SoftDeleteDocuments(query));
        Assert.Throws<ArgumentException>(() => writer.UpdateDocument("id", malformed, Book("new")));
        Assert.Throws<ArgumentException>(() => writer.DeleteDocuments(new BooleanQuery.Builder()
            .Add(query, Occur.Should).Add(new TermQuery("id", "missing"), Occur.Should).Build()));
        Assert.Throws<ArgumentException>(() => writer.UpdateDocuments("id", [("fine", Book("new")), (malformed, Book("new"))]));
        writer.Commit();

        using (var searcher = new IndexSearcher(directory))
        {
            Assert.Equal(2, searcher.Stats.LiveDocCount);
            Assert.Equal(1, searcher.Count(new TermQuery("id", replaced)));
        }

        writer.DeleteDocuments(new TermQuery("id", "\U0001F600"));
        writer.Commit();
        using var after = new IndexSearcher(directory);
        Assert.Equal(1, after.Stats.LiveDocCount);
    }

    #endregion

    private static LeanDocument Book(string id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        return document;
    }

    #region Damaged and changed data

    [Theory(DisplayName = "Merges: A damaged file stops the merge, and the segments stay as they are")]
    [InlineData(".vec")]
    [InlineData(".fdt")]
    [InlineData(".pos")]
    public void DamagedFiles_StopTheMerge(string extension)
    {
        using var directory = new MMapDirectory(_fixture.Path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        for (int segment = 0; segment < 2; segment++)
        {
            for (int i = 0; i < 20; i++)
                writer.AddDocument(Vector($"{segment}-{i}", [i, segment, 1]));
            writer.Commit();
        }

        // Opening finds damage in files this small, so it has to happen after that.
        string damaged = Directory.GetFiles(_fixture.Path, "*" + extension).Order(StringComparer.Ordinal).First();
        using (var file = new FileStream(damaged, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            file.Position = file.Length / 2;
            int value = file.ReadByte();
            file.Position--;
            file.WriteByte((byte)(value ^ 0x01));
        }
        File.SetLastWriteTimeUtc(damaged, File.GetLastWriteTimeUtc(damaged).AddSeconds(1));
        string[] before = SegmentFiles();

        var failure = Assert.Throws<InvalidDataException>(() => writer.ForceMerge(1));

        Assert.Contains(Path.GetFileName(damaged), failure.Message, StringComparison.Ordinal);
        Assert.Equal(before, SegmentFiles());

        string[] SegmentFiles() => [.. Directory.GetFiles(_fixture.Path, "seg_*").Order(StringComparer.Ordinal)];
    }

    [Theory(DisplayName = "Vectors: One changed to a value that is not finite after construction is refused")]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangedVectors_AreRefused(bool block)
    {
        using var directory = new MMapDirectory(_fixture.Path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        float[] values = [1, 2, 3];
        var document = Vector("changed", values);
        values[1] = float.NaN;

        Assert.Throws<ArgumentException>(() =>
        {
            if (block)
                writer.AddDocumentBlock([Vector("child", [1, 2, 3]), document]);
            else
                writer.AddDocument(document);
        });
        writer.AddDocument(Vector("fine", [1, 2, 3]));
        writer.Commit();

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Stats.LiveDocCount);
    }

    private static LeanDocument Vector(string id, float[] values)
    {
        var document = Book(id);
        document.Add(new TextField("body", $"harbour lighthouse {id}"));
        document.Add(new VectorField("vector", values));
        return document;
    }

    #endregion

    #region Long words and patterns

    [Fact(DisplayName = "Wildcard: A pattern with many question marks finds its terms without building millions of states")]
    public void LargeWildcards_FindTheirTerms()
    {
        using var directory = new MMapDirectory(_fixture.Path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        string tail = new('z', 24);
        writer.AddDocument(Book("bca" + tail));
        writer.AddDocument(Book("bcd" + tail));
        writer.AddDocument(Book("bca" + tail + "z"));
        writer.Commit();

        using var searcher = new IndexSearcher(directory);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(1, searcher.Search(new WildcardQuery("id", "*a" + new string('?', 24)), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new WildcardQuery("id", "bc*a" + new string('?', 24)), 10).TotalHits);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 512 << 20);
    }

    [Fact(DisplayName = "Search: A term as long as its text can be found by prefix, wildcard and contained text")]
    public void LongTerms_AreFound()
    {
        using var directory = new MMapDirectory(_fixture.Path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(Book("x" + new string('a', 30_000) + "b"));
        writer.AddDocument(Book("x"));
        writer.Commit();

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(2, searcher.Search(new PrefixQuery("id", "x"), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new WildcardQuery("id", "x*b"), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new WildcardQuery("id", "*ab*"), 10).TotalHits);
    }

    #endregion
}
