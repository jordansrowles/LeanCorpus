using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.StateMachine;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.TwoPhase;

internal sealed class TwoPhaseCommitHarness : IDisposable
{
    private readonly StateMachineTestDirectory _testDirectory = new();
    private readonly string _indexPath;
    private MMapDirectory? _directory;
    private IndexWriter? _writer;

    public TwoPhaseCommitHarness()
    {
        _indexPath = _testDirectory.CreateChildPath("index");
        OpenWriter();
        Writer.Commit();
    }

    public void Add(ModelDocument document) => Writer.AddDocument(document.ToLeanDocument());

    public void Delete(string id) => Writer.DeleteDocuments(new TermQuery("id", id));

    public void Prepare() => Writer.PrepareCommit();

    public void FailPublication()
    {
        // Only the rename that publishes the prepared marker fails.
        string published = $"segments_{Writer.PreparedGeneration}";
        using var plan = new StorageFaultPlan(_indexPath, new StorageRule(FileOperation.Move, StorageEffect.Fail, published));
        Assert.ThrowsAny<IOException>(() => Writer.Commit());
        Assert.Equal(1, plan.HitCount(0));
        Assert.Null(plan.ObservationFailure);
        Assert.False(File.Exists(Path.Combine(_indexPath, published)));
        Writer.Rollback();
    }

    public void Commit() => Writer.Commit();

    public void Rollback() => Writer.Rollback();

    public void Restart()
    {
        CloseWriter();
        OpenWriter();
    }

    public void AssertPrepared(bool expected) => Assert.Equal(expected, Writer.HasPreparedCommit);

    public void AssertCommitted(IReadOnlyDictionary<string, ModelDocument> expected)
    {
        using var directory = new MMapDirectory(_indexPath);
        using var searcher = new IndexSearcher(directory);
        var results = searcher.Search(new MatchAllDocsQuery(), Math.Max(1, expected.Count + 1), TestContext.Current.CancellationToken);
        Assert.Equal(expected.Count, results.TotalHits);
        var actualIds = results.ScoreDocs
            .Select(scoreDocument => searcher.GetStoredFields(scoreDocument.DocId)["id"][0])
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected.Keys.OrderBy(static id => id, StringComparer.Ordinal), actualIds);
    }

    public void Dispose()
    {
        CloseWriter();
        _testDirectory.Dispose();
    }

    private IndexWriter Writer => _writer ?? throw new ObjectDisposedException(nameof(TwoPhaseCommitHarness));

    private void OpenWriter()
    {
        _directory = new MMapDirectory(_indexPath);
        _writer = new IndexWriter(_directory, new IndexWriterConfig { MaxBufferedDocs = 3, MergePolicy = NoMergePolicy.Instance });
    }

    private void CloseWriter()
    {
        _writer?.Dispose();
        _writer = null;
        _directory?.Dispose();
        _directory = null;
    }
}
