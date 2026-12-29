using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// An analyser can fail after part of a document is in the buffer. Only that document, or the block it belongs to, is
/// lost: the documents around it are kept and the writer goes on.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class FailedDocumentTests : IDisposable
{
    private const string Failing = "quick FAILS brown";

    private readonly TestDirectoryFixture _fixture = new();
    private int _indexes;

    public void Dispose() => _fixture.Dispose();

    #region Ways to add a document

    public static TheoryData<string, bool> WaysAndSettings()
    {
        var data = new TheoryData<string, bool>();
        foreach (string way in new[] { "add", "add many", "concurrent", "async", "async concurrent", "block", "async block", "update", "update by query", "update many" })
        {
            data.Add(way, false);
            data.Add(way, true);
        }
        return data;
    }

    [Theory(DisplayName = "Failed Documents: An analyser that fails part-way loses only its own document")]
    [MemberData(nameof(WaysAndSettings))]
    public async Task EveryWay_LosesOnlyTheFailedDocument(string way, bool flushEachDocument)
    {
        string path = NewPath();
        var token = TestContext.Current.CancellationToken;
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(flushEachDocument ? 1 : 1_000)))
        {
            writer.AddDocument(Page("committed", "quick"));
            writer.Commit();
            writer.AddDocument(Page("before", "quick"));

            LeanDocument bad = Page("bad", Failing);
            var failure = await Record.ExceptionAsync(async () =>
            {
                switch (way)
                {
                    case "add": writer.AddDocument(bad); break;
                    case "add many": writer.AddDocuments([bad]); break;
                    case "concurrent": writer.AddDocumentsConcurrent([bad]); break;
                    case "async": await writer.AddDocumentAsync(bad, token); break;
                    case "async concurrent": await writer.AddDocumentsConcurrentAsync([bad], token); break;
                    case "block": writer.AddDocumentBlock([Page("child", "quick"), bad, Page("parent", "quick")]); break;
                    case "async block": await writer.AddDocumentBlockAsync([Page("child", "quick"), bad], token); break;
                    case "update": writer.UpdateDocument("id", "committed", bad); break;
                    case "update by query": writer.UpdateDocuments(new PrefixQuery("id", "comm"), bad); break;
                    default: writer.UpdateDocuments("id", [("committed", bad)]); break;
                }
            });
            Assert.Equal("The analyser failed.", Assert.IsType<FormatException>(failure).Message);

            writer.AddDocument(Page("after", "quick"));
            writer.Commit();
        }

        Assert.Equal("after before committed", Ids(path));
        Assert.Equal("after before committed", Ids(path, new TermQuery("body", "quick")));
        Assert.Equal("", Ids(path, new TermQuery("id", "bad")));
        AssertHealthyAfterMerging(path, "after before committed");
    }

    [Fact(DisplayName = "Failed Documents: A batch of updates keeps the old version from the failed document on")]
    public void UpdateMany_IsWholeForEachDocument()
    {
        string path = NewPath();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocuments([Page("a", "old"), Page("b", "old"), Page("c", "old")]);
            writer.Commit();
            // The new version of a holds the term that b is found by, and no delete of the batch may remove it.
            var replacement = Page("a", "new");
            replacement.Add(new StringField("id", "b"));
            Assert.Throws<FormatException>(() => writer.UpdateDocuments("id",
                [("a", replacement), ("b", Page("b", Failing)), ("c", Page("c", "new"))]));
            writer.Commit();
            Assert.Equal("a", Ids(path, new TermQuery("body", "new")));
            Assert.Equal("b c", Ids(path, new TermQuery("body", "old")));

            writer.UpdateDocuments("id", [("c", Page("c", "new")), ("b", Page("b", "new"))]);
            writer.Commit();
        }

        Assert.Equal("b c", Ids(path, new TermQuery("body", "new")));
    }

    [Fact(DisplayName = "Failed Documents: The children of a failed parent do not join the next block")]
    public void FailedBlock_LeavesNoChildren()
    {
        string path = NewPath();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocumentBlock([Page("child1", "red"), Page("parent1", "book")]);
            Assert.Throws<FormatException>(() => writer.AddDocumentBlock([Page("lost child", "blue"), Page("lost parent", Failing)]));
            writer.AddDocumentBlock([Page("child2", "red"), Page("parent2", "book")]);
            writer.Commit();
        }

        for (int pass = 0; pass < 2; pass++)
        {
            Assert.Equal("parent1 parent2", Ids(path, new BlockJoinQuery(new TermQuery("body", "red"))));
            Assert.Equal("", Ids(path, new BlockJoinQuery(new TermQuery("body", "blue"))));
            AssertHealthyAfterMerging(path, "child1 child2 parent1 parent2");
        }
    }

    #endregion

    #region Causes

    [Theory(DisplayName = "Failed Documents: Whatever fails in analysis, the writer goes on")]
    [InlineData("graph")]
    [InlineData("character filter")]
    [InlineData("offsets")]
    public void Causes_AreContained(string cause)
    {
        var config = new IndexWriterConfig();
        string bad = "swift tree";
        switch (cause)
        {
            case "graph":
                // A synonym of several words needs FlattenGraphFilter after it.
                var synonyms = new SynonymMap();
                synonyms.Add("car park", ["garage"]);
                config.DefaultAnalyser = new Analyser(new WhitespaceTokeniser(), new SynonymGraphFilter(synonyms));
                bad = "swift car park tree";
                break;
            case "character filter":
                config.CharFilters = [new FailingCharFilter()];
                break;
            default:
                config.DefaultAnalyser = new WordAnalyser();
                bad = "swift OFFSETS tree";
                break;
        }

        string path = NewPath();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, config))
        {
            for (int i = 0; i < 3; i++)
            {
                writer.AddDocument(Page("good" + i, "swift"));
                Assert.NotNull(Record.Exception(() => writer.AddDocument(Page("bad", bad))));
            }
            writer.AddDocument(Page("good3", "swift"));
            writer.Commit();
        }

        Assert.Equal("good0 good1 good2 good3", Ids(path, new TermQuery("body", "swift")));
        Assert.Equal("", Ids(path, new TermQuery("body", "tree")));
        AssertHealthyAfterMerging(path, "good0 good1 good2 good3");
    }

    [Theory(DisplayName = "Failed Documents: A damaged buffer stops the writer, even when the analyser hides it")]
    [InlineData(true)]
    [InlineData(false)]
    public void DamagedBuffer_StopsTheWriter(bool hidden)
    {
        string path = NewPath();
        using (var directory = new MMapDirectory(path))
        {
            var analyser = new HidingAnalyser(hidden);
            using var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser, IndexingConcurrency = 1 });
            writer.AddDocument(Page("committed", "quick"));
            writer.Commit();
            writer.AddDocument(Page("before", "quick"));
            writer.DwptPool![0].Postings.Freeze();
            var words = new LeanDocument();
            words.Add(new TextField("body", "quick"));
            Assert.Throws<InvalidOperationException>(() => writer.AddDocument(words));
            Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Page("after", "quick")));
            Assert.ThrowsAny<InvalidOperationException>(writer.Commit);
        }

        Assert.Equal("committed", Ids(path));
    }

    #endregion

    #region Resources

    [Theory(DisplayName = "Failed Documents: Failures alone leave no segment, no memory and no admission slot behind")]
    [InlineData(1)]
    [InlineData(3)]
    public void OnlyFailures_LeaveNothing(int blockSize)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        var config = Config();
        config.MaxQueuedDocs = 4;
        config.IndexingConcurrency = 2;
        using var writer = new IndexWriter(directory, config);
        for (int i = 0; i < 20; i++)
        {
            // The last document of a block fails, or the first.
            LeanDocument[] block = [.. Enumerable.Range(0, blockSize).Select(n => Page("bad", n == (i % 2 == 0 ? blockSize - 1 : 0) ? Failing : "quick"))];
            Assert.Throws<FormatException>(() =>
            {
                if (blockSize == 1)
                    writer.AddDocument(block[0]);
                else
                    writer.AddDocumentBlock(block);
            });
            Assert.Equal(4, writer.BackpressureSemaphore!.CurrentCount);
            Assert.Equal(writer.DwptPool!.Sum(static buffer => buffer.EstimatedRamBytes), Volatile.Read(ref writer.ActiveDwptBytes));
        }

        writer.Commit();
        Assert.Empty(writer.CommittedSegments);

        writer.AddDocuments([.. Enumerable.Range(0, 10).Select(static n => Page("good", "quick"))]);
        writer.Commit();
        Assert.Equal(4, writer.BackpressureSemaphore!.CurrentCount);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(10, searcher.Count(new TermQuery("id", "good")));
    }

    [Theory(DisplayName = "Failed Documents: Failures that stay in the buffer count towards its limits")]
    [InlineData("documents", 1)]
    [InlineData("documents", 2)]
    [InlineData("memory", 1)]
    [InlineData("memory", 2)]
    public void FailuresBesideAGoodDocument_AreFlushedInTime(string limit, int blockSize)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        var config = Config(limit == "documents" ? 10 : 100_000);
        config.MaxQueuedDocs = 0;
        config.RamPerThreadHardLimitMB = limit == "memory" ? 1 : 0;
        using var writer = new IndexWriter(directory, config);
        for (int round = 0; round < 3; round++)
        {
            writer.AddDocument(Page("good", "quick"));
            for (int i = 0; i < 12; i++)
            {
                LeanDocument bad = Page("bad", "quick");
                bad.Add(new BinaryField("bytes", new byte[200_000]));
                bad.Add(new TextField("body", Failing));
                Assert.Throws<FormatException>(() =>
                {
                    if (blockSize == 1)
                        writer.AddDocument(bad);
                    else
                        writer.AddDocumentBlock([Page("bad", "quick"), bad]);
                });
                var buffer = Assert.Single(writer.DwptPool!);
                Assert.True(limit == "documents" ? buffer.DocCount < 10 : buffer.EstimatedRamBytes < 1024 * 1024,
                    $"{buffer.DocCount} documents and {buffer.EstimatedRamBytes} bytes are still buffered.");
            }
        }

        writer.Commit();
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(3, searcher.Count(new TermQuery("body", "quick")));
    }

    [Fact(DisplayName = "Failed Documents: Slots of a failed block beside other documents come back with their flush")]
    public void FailedBlockBesideOthers_KeepsSlotsOfBufferedDocuments()
    {
        using var directory = new MMapDirectory(NewPath());
        var config = Config();
        config.MaxQueuedDocs = 10;
        using var writer = new IndexWriter(directory, config);
        writer.AddDocument(Page("good", "quick"));
        // Two of the three documents reach the buffer.
        Assert.Throws<FormatException>(() => writer.AddDocumentBlock([Page("bad", "quick"), Page("bad", Failing), Page("bad", "quick")]));
        Assert.Equal(7, writer.BackpressureSemaphore!.CurrentCount);
        writer.Commit();
        Assert.Equal(10, writer.BackpressureSemaphore!.CurrentCount);
    }

    #endregion

    #region Random changes

    public static TheoryData<int> Seeds => [.. Enumerable.Range(0, 24)];

    [Theory(DisplayName = "Failed Documents: Random changes with failures match a list of what should be there")]
    [MemberData(nameof(Seeds))]
    public void RandomChanges_MatchTheModel(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data, not security.
        bool sorted = seed % 4 == 1;
        string path = NewPath();
        var config = Config(seed % 3 == 0 ? 3 : 1_000);
        config.UseCompoundFile = seed % 2 == 0;
        config.StoreTermVectors = seed % 5 == 0;
        config.IndexSort = sorted ? new IndexSort(SortField.Numeric("size", descending: true)) : null;
        config.DurableCommits = false;
        var expected = new Dictionary<string, (string Key, int Size)>();
        int next = 0;

        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, config))
        {
            for (int step = 0; step < 120; step++)
            {
                string key = "key" + random.Next(8);
                bool fails = random.Next(3) == 0;
                switch (random.Next(sorted ? 6 : 8))
                {
                    case 0 or 1:
                        var addition = New(key, fails, out var added);
                        if (Run(() => writer.AddDocument(addition), fails))
                            expected.Add(added.Id, added.Value);
                        break;
                    case 2 or 3:
                        var update = New(key, fails, out var updated);
                        if (Run(() => writer.UpdateDocument("key", key, update), fails))
                        {
                            Remove(key);
                            expected.Add(updated.Id, updated.Value);
                        }
                        break;
                    case 4:
                        writer.DeleteDocuments(new TermQuery("key", key));
                        Remove(key);
                        break;
                    case 5:
                        if (random.Next(3) == 0)
                            writer.Commit();
                        break;
                    default:
                        var child = New(key, failing: false, out var first);
                        var parent = New(key, fails, out var second);
                        LeanDocument[] block = random.Next(2) == 0 ? [child, parent] : [parent, child];
                        if (Run(() => writer.AddDocumentBlock(block), fails))
                        {
                            expected.Add(first.Id, first.Value);
                            expected.Add(second.Id, second.Value);
                        }
                        break;
                }

                if (step % 20 == 19)
                {
                    using var fresh = new IndexSearcher(directory, writer.GetNrtSegments());
                    AssertMatches(fresh);
                }
            }

            writer.Commit();
            using (var searcher = new IndexSearcher(directory))
                AssertMatches(searcher);
            writer.ForceMerge(1);
            using (var searcher = new IndexSearcher(directory))
                AssertMatches(searcher);
            Assert.True(IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).IsHealthy);
        }

        void Remove(string key)
        {
            foreach (string id in expected.Where(pair => pair.Value.Key == key).Select(static pair => pair.Key).ToList())
                expected.Remove(id);
        }

        LeanDocument New(string key, bool failing, out (string Id, (string Key, int Size) Value) made)
        {
            string id = "d" + next++;
            int size = random.Next(1, 100);
            made = (id, (key, size));
            var document = Page(id, failing ? Failing : "quick " + key, size);
            document.Add(new StringField("key", key));
            return document;
        }

        static bool Run(Action change, bool fails)
        {
            if (!fails)
            {
                change();
                return true;
            }
            Assert.Throws<FormatException>(change);
            return false;
        }

        void AssertMatches(IndexSearcher searcher)
        {
            Assert.Equal(Join(expected.Keys), Join(Find(searcher, new MatchAllDocsQuery())));
            Assert.Equal(expected.Count, searcher.Count(new TermQuery("body", "quick")));
            Assert.Equal(0, searcher.Count(new TermQuery("body", "brown")));
            for (int k = 0; k < 8; k++)
            {
                string key = "key" + k;
                string wanted = Join(expected.Where(pair => pair.Value.Key == key).Select(static pair => pair.Key));
                Assert.Equal(wanted, Join(Find(searcher, new TermQuery("key", key))));
                Assert.Equal(wanted, Join(Find(searcher, new PhraseQuery("body", "quick", key))));
            }
            Assert.Equal(
                Join(expected.Where(static pair => pair.Value.Size < 50).Select(static pair => pair.Key)),
                Join(Find(searcher, new RangeQuery("size", 0, 49))));
            Assert.Equal(
                expected.Values.Select(static value => value.Size).Order(),
                searcher.Search(new MatchAllDocsQuery(), 1_000, SortField.Numeric("size")).ScoreDocs
                    .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["size"][0], System.Globalization.CultureInfo.InvariantCulture)));
        }
    }

    #endregion

    #region Helpers

    private string NewPath() => Path.Combine(_fixture.Path, $"index-{_indexes++}");

    private static IndexWriterConfig Config(int maxBufferedDocs = 1_000) => new()
    {
        DefaultAnalyser = new WordAnalyser(),
        MaxBufferedDocs = maxBufferedDocs,
        IndexingConcurrency = 1,
        Schema = FieldUsageSchemas.SortAndFacet,
    };

    /// <summary>A document with fields of every kind before and after the text that can fail.</summary>
    private static LeanDocument Page(string id, string body, int size = 1)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new NumericField("size", size, stored: true));
        document.Add(new Int64Field("count", size));
        document.Add(new VectorField("vector", new float[] { size, 1 }));
        document.Add(new GeoPointField("place", 51.5, -0.1));
        document.Add(new LatLonShapeField("area", new GeoRectangle(0, 0, 1, 1)));
        document.Add(new TextField("body", body));
        document.Add(new TextField("title", "quick"));
        document.Add(new StringField("tail", id));
        return document;
    }

    private static string Join(IEnumerable<string> ids) => string.Join(' ', ids.Order(StringComparer.Ordinal));

    private static IEnumerable<string> Find(IndexSearcher searcher, Query query)
        => searcher.Search(query, 1_000, TestContext.Current.CancellationToken).ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]);

    private static string Ids(string path, Query? query = null)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        return Join(Find(searcher, query ?? new MatchAllDocsQuery()));
    }

    private static void AssertHealthyAfterMerging(string path, string ids)
    {
        using var directory = new MMapDirectory(path);
        Assert.True(IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).IsHealthy);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = new WordAnalyser(), AcceptAnalysisIdentityChanges = true }))
        {
            writer.AddDocument(Page("extra", "quick"));
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("id", "extra"));
            writer.ForceMerge(1);
            writer.Commit();
        }

        Assert.True(IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).IsHealthy);
        Assert.Equal(ids, Ids(path));
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(ids.Split(' ').Length, searcher.GetSegmentReaders().Sum(static reader => reader.Info.LiveDocCount));
    }

    /// <summary>Splits at spaces, and fails or gives a wrong offset when it meets a certain word.</summary>
    private sealed class WordAnalyser : IThreadLocalAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            int start = 0;
            foreach (string word in input.ToString().Split(' '))
            {
                if (word == "FAILS")
                    throw new FormatException("The analyser failed.");
                sink.Add(word, start, word == "OFFSETS" ? start - 1 : start + word.Length);
                start += word.Length + 1;
            }
        }

        public IAnalyser CreateThreadLocalAnalyser() => new WordAnalyser();
    }

    private sealed class HidingAnalyser(bool hides) : IThreadLocalAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            try
            {
                sink.Add(input, 0, input.Length);
            }
            catch (InvalidOperationException) when (hides)
            {
                // The writer has to notice by itself.
            }
        }

        public IAnalyser CreateThreadLocalAnalyser() => new HidingAnalyser(hides);
    }

    private sealed class FailingCharFilter : ICharFilter
    {
        public CharFilterResult Filter(ReadOnlySpan<char> input)
            => input.Contains("tree", StringComparison.Ordinal)
                ? throw new FormatException("The character filter failed.")
                : new CharFilterResult(input.ToString());
    }

    #endregion
}
