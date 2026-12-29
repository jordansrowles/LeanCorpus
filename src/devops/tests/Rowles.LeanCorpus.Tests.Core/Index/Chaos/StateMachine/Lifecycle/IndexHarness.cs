using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.StateMachine;
using Rowles.LeanCorpus.Diagnostics;
using System.Globalization;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class IndexHarness : IDisposable
{
    /// <summary>
    /// A numeric range file whose marker is damaged is ignored, and searches use the exact route instead.
    /// Every other byte of every codec file is checked.
    /// </summary>
    internal static int UncheckedBytes(string file) => Path.GetExtension(file) is ".bkd" or ".bkdl" ? sizeof(uint) : 0;

    private readonly StateMachineTestDirectory _testDirectory = new();
    private readonly string _indexPath;
    private MMapDirectory? _writerDirectory;
    private IndexWriter? _writer;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _reportedDamage = new();
    private MMapDirectory? _checkedDirectory;
    private IndexSearcher? _checkedSearcher;
    private string[] _checkedIds = [];
    private int _damagedCopies;
    private IndexModel? _last;
    private bool _disposed;

    public IndexHarness()
    {
        _indexPath = _testDirectory.CreateChildPath("index");
        OpenWriter();
        _writer!.Commit();
    }

    public void Add(ModelDocument document)
    {
        Writer.AddDocument(document.ToLeanDocument());
    }

    public void AddBatch(IReadOnlyList<ModelDocument> documents)
    {
        Writer.AddDocuments(documents.Select(document => document.ToLeanDocument()).ToArray());
    }

    public void AddAsync(ModelDocument document)
    {
        Writer.AddDocumentAsync(document.ToLeanDocument()).AsTask().GetAwaiter().GetResult();
    }

    public void AddBatchAsync(IReadOnlyList<ModelDocument> documents)
    {
        Writer.AddDocumentsAsync(documents.Select(document => document.ToLeanDocument()).ToArray())
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }

    public void Delete(string id)
    {
        Writer.DeleteDocuments(new TermQuery("id", id));
    }

    public void Update(ModelDocument replacement)
    {
        Writer.UpdateDocument("id", replacement.Id, replacement.ToLeanDocument());
    }

    public void UpdateByQuery(ModelDocument replacement)
    {
        Writer.UpdateDocuments(
            new TermQuery("id", replacement.Id),
            replacement.ToLeanDocument());
    }

    internal void ObservePublication()
    {
        var reached = new List<StoreCheckpoint>();
        using var observer = Writer.RegisterCheckpointObserver(reached.Add);
        Writer.Commit();
        Assert.Null(observer.Failure);
        Assert.Contains(StoreCheckpoint.AfterCommitPublication, reached);
        Assert.Equal(StoreCheckpoint.CommitReturned, reached.Last());
    }

    public void Commit()
    {
        Writer.Commit();
    }

    public void ForceMerge()
    {
        Writer.Commit();
        Writer.ForceMerge(1);
        Assert.True(Writer.CommittedSegments.Count <= 1);
    }

    public void OpenCheckedSearcher(IReadOnlyDictionary<string, ModelDocument> committed)
    {
        CloseCheckedSearcher();
        _checkedIds = committed.Keys.Order(StringComparer.Ordinal).ToArray();
        _checkedDirectory = new MMapDirectory(_indexPath);
        _checkedSearcher = new IndexSearcher(_checkedDirectory, new IndexSearcherConfig
        {
            FileCheckMode = FileCheckMode.Background,
            FileDamaged = damage => _reportedDamage.Enqueue(damage.ToString()!),
        });
    }

    public void FinishFileCheck()
    {
        if (_checkedSearcher is null)
            return;

        // Later steps may have replaced or removed the files this searcher holds.
        // An index without segments has no files to check.
        if (_checkedSearcher.FileChecker is { } checker)
            Assert.True(checker.Wait(TimeSpan.FromSeconds(30)), "The file check did not finish.");
        else
            Assert.Empty(_checkedIds);
        Assert.Empty(_reportedDamage);
        var results = _checkedSearcher.Search(new MatchAllDocsQuery(), _checkedIds.Length + 1, CancellationToken.None);
        Assert.Equal(_checkedIds, results.ScoreDocs
            .Select(hit => ReadStoredValue(_checkedSearcher.GetStoredFields(hit.DocId), "id"))
            .Order(StringComparer.Ordinal));
        CloseCheckedSearcher();
    }

    public void CheckDamagedCopy(int choice)
    {
        string copy = _testDirectory.CreateChildPath($"damaged-{_damagedCopies++}");
        Directory.CreateDirectory(copy);
        // Only the latest commit's files: a background flush may still be writing others.
        string commit = IndexFileInspector.FindCommitFiles(_indexPath)[0].FilePath;
        File.Copy(commit, Path.Combine(copy, Path.GetFileName(commit)));
        foreach (string segment in IndexRecovery.RecoverLatestCommit(_indexPath, cleanupOrphans: false)?.SegmentIds ?? [])
        {
            foreach (string file in Directory.GetFiles(_indexPath, segment + ".*"))
                File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        }

        // Statistics (.json) are plain JSON without a checksum: they are worked out again when unreadable.
        string[] candidates = Directory.GetFiles(copy)
            .Where(file => Path.GetFileName(file) != Path.GetFileName(commit)
                && Path.GetExtension(file) != ".json" && new FileInfo(file).Length > UncheckedBytes(file))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0)
            return;

        string damaged = candidates[choice % candidates.Length];
        byte[] bytes = File.ReadAllBytes(damaged);
        int skipped = UncheckedBytes(damaged);
        bytes[skipped + choice % (bytes.Length - skipped)] ^= (byte)(1 << (choice % 8));
        File.WriteAllBytes(damaged, bytes);

        var reported = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var directory = new MMapDirectory(copy);
        try
        {
            using var searcher = new IndexSearcher(directory, new IndexSearcherConfig
            {
                FileCheckMode = FileCheckMode.Background,
                FileDamaged = damage => reported.Enqueue(damage.ToString()!),
            });
            Assert.True(searcher.FileChecker!.Wait(TimeSpan.FromSeconds(30)), "The file check did not finish.");
        }
        catch (InvalidDataException)
        {
            return;
        }

        Assert.True(!reported.IsEmpty, $"A changed bit in {Path.GetFileName(damaged)} was not reported.");
    }

    public void Reopen()
    {
        CloseWriter();
        OpenWriter();
    }

    public void AssertCommitted(IReadOnlyDictionary<string, ModelDocument> expected)
        => AssertCommittedDocuments(expected);

    public void AssertCommitted(IndexModel model)
    {
        _last = model;
        AssertCommittedDocuments(model.Committed);
    }

    /// <summary>Commits what the last steps left, so that a wrong change shows even when no later step commits it.</summary>
    public void CommitTheRest()
    {
        if (_last is null)
            return;
        Commit();
        AssertCommittedDocuments(_last.Commit().Committed);
    }

    private void AssertCommittedDocuments(IReadOnlyDictionary<string, ModelDocument> expected)
    {
        var actual = ReadDocuments(new MatchAllDocsQuery(), expected.Count);

        Assert.Equal(expected.Count, actual.Count);
        foreach (var expectedDocument in expected.Values)
        {
            Assert.True(actual.TryGetValue(expectedDocument.Id, out var actualDocument),
                $"Committed document '{expectedDocument.Id}' was not found.");
            Assert.Equal(expectedDocument, actualDocument);
        }
    }

    public void AssertSearch(SearchSpec search, IReadOnlyDictionary<string, ModelDocument> committed)
    {
        string[] expectedIds = committed.Values
            .Where(search.Matches)
            .Select(static document => document.Id)
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();

        var actualIds = ReadSearchIds(search.ToQuery(), expectedIds.Length);
        Assert.Equal(expectedIds, actualIds);
    }

    public void AssertLinq(LinqSpec query, IReadOnlyDictionary<string, ModelDocument> committed)
    {
        using var directory = new MMapDirectory(_indexPath);
        using var searcher = new IndexSearcher(directory);
        query.AssertSameAnswers(ModelDocumentMap.Open(searcher), committed.Values.AsQueryable());
    }

    public void AssertQuery(QuerySpec query, IReadOnlyDictionary<string, ModelDocument> committed)
    {
        using var directory = new MMapDirectory(_indexPath);
        using var searcher = new IndexSearcher(directory);
        query.AssertSameAnswers(searcher, [.. committed.Values]);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CloseCheckedSearcher();
        CloseWriter();
        _testDirectory.Dispose();
    }

    private IndexWriter Writer => _writer ?? throw new ObjectDisposedException(nameof(IndexHarness));

    private void OpenWriter()
    {
        _writerDirectory = new MMapDirectory(_indexPath);
        _writer = new IndexWriter(_writerDirectory, CreateWriterConfig());
    }

    private void CloseCheckedSearcher()
    {
        _checkedSearcher?.Dispose();
        _checkedSearcher = null;
        _checkedDirectory?.Dispose();
        _checkedDirectory = null;
    }

    private void CloseWriter()
    {
        _writer?.Dispose();
        _writer = null;
        _writerDirectory?.Dispose();
        _writerDirectory = null;
    }

    private Dictionary<string, ModelDocument> ReadDocuments(Query query, int expectedCount)
    {
        using var directory = new MMapDirectory(_indexPath);
        using var searcher = new IndexSearcher(directory);
        var results = searcher.Search(query, Math.Max(1, expectedCount + 1));
        var documents = new Dictionary<string, ModelDocument>(StringComparer.Ordinal);

        foreach (var scoreDocument in results.ScoreDocs)
        {
            var stored = searcher.GetStoredFields(scoreDocument.DocId);
            string id = ReadStoredValue(stored, "id");
            string category = ReadStoredValue(stored, "category");
            int price = int.Parse(ReadStoredValue(stored, "price"), CultureInfo.InvariantCulture);
            string body = ReadStoredValue(stored, "body");
            documents.Add(id, new ModelDocument(id, category, price, body));
        }

        return documents;
    }

    private string[] ReadSearchIds(Query query, int expectedCount)
    {
        using var directory = new MMapDirectory(_indexPath);
        using var searcher = new IndexSearcher(directory);
        var results = searcher.Search(query, Math.Max(1, expectedCount + 1));

        Assert.Equal(expectedCount, results.TotalHits);

        return results.ScoreDocs
            .Select(scoreDocument => ReadStoredValue(searcher.GetStoredFields(scoreDocument.DocId), "id"))
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();
    }

    private static string ReadStoredValue(
        IReadOnlyDictionary<string, IReadOnlyList<string>> stored,
        string field)
    {
        Assert.True(stored.TryGetValue(field, out var values), $"Stored field '{field}' was not found.");
        Assert.NotNull(values);
        Assert.NotEmpty(values!);
        return values![0];
    }

    private static IndexWriterConfig CreateWriterConfig() => new()
    {
        Schema = FieldUsageSchemas.SortAndFacet,
        MaxBufferedDocs = 3,
        MergePolicy = NoMergePolicy.Instance,
        VectorQuantisation = VectorQuantisation.None,
        HnswSeed = 42,
    };
}
