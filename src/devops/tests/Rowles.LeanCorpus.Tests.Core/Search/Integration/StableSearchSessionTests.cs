using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Ranking;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class StableSearchSessionTests : IDisposable
{
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "lc_session_");
    public StableSearchSessionTests() { Directory.CreateDirectory(_path); Seed(12); }
    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_path);

    [Theory]
    [MemberData(nameof(Sorts), DisableDiscoveryEnumeration = true)]
    public void PagesEqualOneShotForEverySupportedSort(SortField[] sorts)
    {
        using var directory = new MMapDirectory(_path);
        using var searchers = new SearcherManager(directory, new SearcherManagerConfig { SearcherConfig = new IndexSearcherConfig { ParallelSearch = true } });
        using var sessions = new SearchSessionManager(searchers);
        using var session = sessions.OpenSession();
        var query = new TermQuery("body", "common");
        using var serial = new IndexSearcher(directory, new IndexSearcherConfig { ParallelSearch = false });
        var expected = serial.Search(query, 12, sorts).ScoreDocs.Select(static hit => hit.DocId).ToArray();
        Assert.Equal(expected, ReadAll(session, query, 3, sorts));
    }

    [Fact]
    public void MaximumRetainedGenerationsRefusesSessionsOnMoreCommits()
    {
        using var directory = new MMapDirectory(_path);
        using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers, new SearchSessionOptions { MaximumRetainedGenerations = 1 });
        using var first = sessions.OpenSession();
        using var sameCommit = sessions.OpenSession();

        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            Add(writer, 99);
            writer.Commit();
        }
        Assert.True(searchers.MaybeRefresh());

        AssertFailure(SearchSessionFailureReason.ResourceLimit, () => sessions.OpenSession());
    }

    [Fact]
    public void AnEndlessLifetimeOpensASessionThatDoesNotExpire()
    {
        using var directory = new MMapDirectory(_path);
        using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers, new SearchSessionOptions { MaximumLifetime = TimeSpan.MaxValue });

        using (var session = sessions.OpenSession())
            Assert.Equal(12, session.Search(new TermQuery("body", "common"), 20).Results.TotalHits);
        Assert.Equal(0, searchers.GetDiagnostics().ActiveLeases);
    }

    [Fact]
    public void ASessionThatFailsToOpenGivesItsSearcherBack()
    {
        using var directory = new MMapDirectory(_path);
        using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers, new SearchSessionOptions { TimeProvider = new BrokenClock() });

        Assert.Throws<InvalidOperationException>(() => sessions.OpenSession());
        Assert.Equal(0, searchers.GetDiagnostics().ActiveLeases);
    }

    [Theory]
    [InlineData(SearchSessionLimitPolicy.RejectNew)]
    [InlineData(SearchSessionLimitPolicy.EvictOldest)]
    public void AClosedSessionCountsUntilItsSearchEnds(SearchSessionLimitPolicy policy)
    {
        using var directory = new MMapDirectory(_path);
        using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers,
            new SearchSessionOptions { MaximumRetainedGenerations = 1, LimitPolicy = policy });
        using var first = sessions.OpenSession();
        bool ran = false;

        IndexSearcher searcher = searchers.UsingSearcher(static current => current);
        searcher.SearchExecutionCheckpointForTesting = _ =>
        {
            searcher.SearchExecutionCheckpointForTesting = null;
            ran = true;
            first.Dispose();
            using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
            {
                Add(writer, 99);
                writer.Commit();
            }
            Assert.True(searchers.MaybeRefresh());

            Assert.Single(sessions.GetDiagnostics().RetainedGenerations);
            AssertFailure(SearchSessionFailureReason.ResourceLimit, () => sessions.OpenSession());
        };
        first.Search(new TermQuery("body", "common"), 1, sorts: [SortField.Numeric("rank")]);

        Assert.True(ran);
        Assert.Empty(sessions.GetDiagnostics().RetainedGenerations);
        using var second = sessions.OpenSession();
        Assert.Equal(13, second.Search(new TermQuery("body", "common"), 20).Results.TotalHits);
    }

    private sealed class BrokenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("The clock is broken.");
    }

    [Fact]
    public void MaximumCursorBytesRefusesLongerCursors()
    {
        using var directory = new MMapDirectory(_path);
        using var searchers = new SearcherManager(directory);
        using var small = new SearchSessionManager(searchers, new SearchSessionOptions { MaximumCursorBytes = 256 });
        using var normal = new SearchSessionManager(searchers);
        using var smallSession = small.OpenSession();
        using var normalSession = normal.OpenSession();
        var query = new TermQuery("body", "common");
        string ranking = new('r', 300);

        Assert.NotNull(normalSession.Search(query, 2, rankingIdentity: ranking).NextCursor);
        AssertFailure(SearchSessionFailureReason.InvalidCursor, () => smallSession.Search(query, 2, rankingIdentity: ranking));
    }

    [Fact]
    public void MaximumCursorBytesCanBeUnlimited()
    {
        using var directory = new MMapDirectory(_path);
        using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers, new SearchSessionOptions { MaximumCursorBytes = int.MaxValue });
        using var session = sessions.OpenSession();
        var query = new TermQuery("body", "common");
        var first = session.Search(query, 2);
        var second = session.Search(query, 2, cursor: first.NextCursor);

        Assert.Equal(2, second.Results.ScoreDocs.Length);
        Assert.Empty(first.Results.ScoreDocs.Select(hit => hit.DocId).Intersect(second.Results.ScoreDocs.Select(hit => hit.DocId)));
    }

    [Fact]
    public void SessionRemainsStableAcrossCommitDeleteAndRefresh()
    {
        using var directory = new MMapDirectory(_path);
        using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers);
        using var session = sessions.OpenSession();
        var query = new TermQuery("body", "common");
        var first = session.Search(query, 4);

        using (var writer = new IndexWriter(directory, new IndexWriterConfig { SoftDeletesEnabled = true }))
        {
            writer.DeleteDocuments(new TermQuery("id", "doc-00"));
            writer.SoftDeleteDocuments(new TermQuery("id", "doc-01"));
            Add(writer, 99); writer.Commit();
            writer.ForceMerge(1);
        }
        Assert.True(searchers.MaybeRefresh());
        var oldIds = first.Results.ScoreDocs.Select(static d => d.DocId)
            .Concat(ReadAll(session, query, 4, [SortField.Score], first.NextCursor)).ToArray();
        Assert.Equal(Enumerable.Range(0, 12), oldIds);
        using var fresh = sessions.OpenSession();
        Assert.Equal(11, ReadAll(fresh, query, 20, [SortField.Score]).Length);
    }

    [Fact]
    public void CursorIsBoundToQuerySortSessionAndRankingIdentity()
    {
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory); using var sessions = new SearchSessionManager(searchers);
        using var first = sessions.OpenSession(); using var second = sessions.OpenSession();
        var page = first.Search(new TermQuery("body", "common"), 2, sorts: [SortField.Score], rankingIdentity: "profile-a");
        AssertFailure(SearchSessionFailureReason.IncompatibleCursor, () => first.Search(new TermQuery("body", "other"), 2, page.NextCursor, [SortField.Score], "profile-a"));
        AssertFailure(SearchSessionFailureReason.IncompatibleCursor, () => first.Search(new TermQuery("body", "common"), 2, page.NextCursor, [SortField.DocId], "profile-a"));
        AssertFailure(SearchSessionFailureReason.IncompatibleCursor, () => first.Search(new TermQuery("body", "common"), 2, page.NextCursor, [SortField.Score], "profile-b"));
        AssertFailure(SearchSessionFailureReason.IncompatibleCursor, () => second.Search(new TermQuery("body", "common"), 2, page.NextCursor, [SortField.Score], "profile-a"));
    }

    [Fact]
    public void ShapeQueryCursorIdentityIncludesGeometryAndRelation()
    {
        using (var directory = new MMapDirectory(_path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            foreach (XYRectangle rectangle in new[]
                     {
                         new XYRectangle(-1, -1, 1, 1),
                         new XYRectangle(-2, -2, 2, 2),
                     })
            {
                var document = new LeanDocument();
                document.Add(new XYShapeField("session-area", rectangle));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var directoryForSearch = new MMapDirectory(_path);
        using var searchers = new SearcherManager(directoryForSearch);
        using var sessions = new SearchSessionManager(searchers);
        using var session = sessions.OpenSession();
        var query = new XYShapeQuery("session-area", SpatialRelation.Intersects, new XYPoint(0, 0));
        var page = session.Search(query, 1);
        Assert.NotNull(page.NextCursor);

        AssertFailure(
            SearchSessionFailureReason.IncompatibleCursor,
            () => session.Search(
                new XYShapeQuery("session-area", SpatialRelation.Intersects, new XYPoint(0.25f, 0)),
                1,
                page.NextCursor));
        AssertFailure(
            SearchSessionFailureReason.IncompatibleCursor,
            () => session.Search(
                new XYShapeQuery("session-area", SpatialRelation.Contains, new XYPoint(0, 0)),
                1,
                page.NextCursor));
    }

    [Fact]
    public void IntegrityProtectedCursorRejectsTampering()
    {
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers, new SearchSessionOptions { CursorIntegrityKey = Enumerable.Range(0, 32).Select(static i => (byte)i).ToArray() });
        using var session = sessions.OpenSession(); var query = new TermQuery("body", "common"); var page = session.Search(query, 2);
        string token = page.NextCursor!;

        // The first character of each part carries only payload or signature bits, so the altered
        // token is still canonical and only the signature comparison can reject it.
        int signature = token.IndexOf('.') + 1;
        foreach (int index in new[] { 0, signature })
        {
            string altered = token[..index] + (token[index] == 'a' ? 'b' : 'a') + token[(index + 1)..];
            AssertFailure(SearchSessionFailureReason.IntegrityFailure, () => session.Search(query, 2, altered));
        }
        Assert.Equal(2, sessions.GetDiagnostics().IntegrityFailures);
        Assert.NotEmpty(session.Search(query, 2, token).Results.ScoreDocs);
    }

    [Fact]
    public void ExpiryAndResourceLimitsAreExplicit()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers, new SearchSessionOptions { MaximumLifetime = TimeSpan.FromMinutes(1), MaximumConcurrentSessions = 1, TimeProvider = time });
        using var first = sessions.OpenSession();
        AssertFailure(SearchSessionFailureReason.ResourceLimit, () => sessions.OpenSession());
        time.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        first.Search(new TermQuery("body", "common"), 2);
        time.Advance(TimeSpan.FromTicks(1));
        AssertFailure(SearchSessionFailureReason.Expired, () => first.Search(new TermQuery("body", "common"), 2));
        Assert.Equal(1, sessions.GetDiagnostics().Expired);
    }

    [Fact]
    public void OldestSessionCanBeEvictedAndLeaseReleased()
    {
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers, new SearchSessionOptions { MaximumConcurrentSessions = 1, LimitPolicy = SearchSessionLimitPolicy.EvictOldest });
        using var first = sessions.OpenSession(); using var second = sessions.OpenSession();
        AssertFailure(SearchSessionFailureReason.Evicted, () => first.Search(new TermQuery("body", "common"), 1));
        Assert.Single(second.Search(new TermQuery("body", "common"), 1).Results.ScoreDocs);
        Assert.Equal(1, sessions.GetDiagnostics().Evicted);
    }

    [Fact]
    public void UnsupportedRankingPipelineAndMissingGenerationAreRejected()
    {
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory); using var sessions = new SearchSessionManager(searchers);
        AssertFailure(SearchSessionFailureReason.MissingGeneration, () => sessions.OpenSession(int.MaxValue));
        using var session = sessions.OpenSession();
        var profile = new RankingProfile("web", "1", new RankingPipeline([new ScoreFunctionStage("score", DoubleValuesSource.Scores, RankingScoreCombination.Add, 10)]));
        AssertFailure(SearchSessionFailureReason.UnsupportedPagination, () => session.Search(new RankingSearchRequest(new TermQuery("body", "common"), 2, profile)));
    }

    [Fact]
    public void FusionQueriesAreRejectedForCursorSessions()
    {
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory); using var sessions = new SearchSessionManager(searchers);
        using var session = sessions.OpenSession();
        var fusion = new RrfQuery().Add(new TermQuery("body", "common")).Add(new TermQuery("body", "rare"));
        AssertFailure(SearchSessionFailureReason.UnsupportedPagination, () => session.Search(fusion, 2));
    }

    [Fact]
    public void DiagnosticsCountSharedGenerationBytesOnce()
    {
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory); using var sessions = new SearchSessionManager(searchers);
        using var first = sessions.OpenSession(); using var second = sessions.OpenSession();
        var diagnostics = sessions.GetDiagnostics();
        Assert.Equal(2, diagnostics.ActiveSessions); Assert.Single(diagnostics.RetainedGenerations);
        Assert.Equal(2, diagnostics.RetainedGenerations[0].SessionCount); Assert.True(diagnostics.RetainedGenerations[0].RetainedBytes > 0);
    }

    [Fact]
    public void RetainedByteLimitRejectsSnapshotBeforePublishingSession()
    {
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers, new SearchSessionOptions { MaximumRetainedBytes = 1 });
        AssertFailure(SearchSessionFailureReason.ResourceLimit, () => sessions.OpenSession());
        Assert.Equal(0, sessions.GetDiagnostics().ActiveSessions);
    }

    [Fact]
    public void MalformedCursorFuzzOnlyReturnsTypedFailures()
    {
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory);
        using var sessions = new SearchSessionManager(searchers, new SearchSessionOptions { CursorIntegrityKey = Enumerable.Repeat((byte)7, 32).ToArray() });
        using var session = sessions.OpenSession(); var query = new TermQuery("body", "common");
        var random = new Random(42);
        for (int i = 0; i < 250; i++)
        {
            string token = Convert.ToBase64String(Enumerable.Range(0, random.Next(1, 128)).Select(_ => (byte)random.Next(256)).ToArray());
            var exception = Record.Exception(() => session.Search(query, 2, token));
            Assert.IsType<SearchSessionException>(exception);
        }
    }

    [Fact]
    public async Task ConcurrentSearchAndCloseReleaseSessionSafely()
    {
        using var directory = new MMapDirectory(_path); using var searchers = new SearcherManager(directory); using var sessions = new SearchSessionManager(searchers);
        using var session = sessions.OpenSession(); var query = new TermQuery("body", "common");
        int hits = session.Search(query, 2).Results.ScoreDocs.Length;
        Assert.True(hits > 0);

        // Close only once every task is searching, and let each one search until it is told the session has closed.
        using var allSearching = new CountdownEvent(8);
        var searches = Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
        {
            for (int count = 0; ; count++)
            {
                try { Assert.Equal(hits, session.Search(query, 2).Results.ScoreDocs.Length); }
                catch (SearchSessionException ex) when (ex.Reason == SearchSessionFailureReason.Closed) { return count; }
                if (count == 0)
                    allSearching.Signal();
            }
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        Assert.True(allSearching.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        sessions.Close(session.Id);

        Assert.All(await Task.WhenAll(searches).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), static count => Assert.True(count > 0));
        Assert.Equal(0, sessions.GetDiagnostics().ActiveSessions);
    }

    public static TheoryData<SortField[]> Sorts
    {
        get
        {
            var data = new TheoryData<SortField[]>();
            data.Add([SortField.Score]); data.Add([SortField.DocId]); data.Add([SortField.Numeric("rank")]);
            data.Add([SortField.Int64("ordinal", descending: true)]);
            data.Add([SortField.String("group"), SortField.Numeric("rank", descending: true)]);
            data.Add([SortField.SortedNumeric("multi", SortValueSelector.Max, descending: true)]);
            return data;
        }
    }

    private int[] ReadAll(SearchSession session, Query query, int size, SortField[] sorts, string? cursor = null)
    {
        var ids = new List<int>();
        do { var page = session.Search(query, size, cursor, sorts); ids.AddRange(page.Results.ScoreDocs.Select(static hit => hit.DocId)); cursor = page.NextCursor; } while (cursor is not null);
        return ids.ToArray();
    }
    private void Seed(int count)
    {
        using var directory = new MMapDirectory(_path); using var writer = new IndexWriter(directory, new IndexWriterConfig());
        for (int i = 0; i < count; i++) { Add(writer, i); if (i % 4 == 3) writer.Commit(); } writer.Commit();
    }
    private static void Add(IndexWriter writer, int value)
    {
        var document = new LeanDocument(); document.Add(new StringField("id", $"doc-{value:00}")); document.Add(new TextField("body", "common"));
        document.Add(new NumericField("rank", value % 4)); document.Add(new Int64Field("ordinal", value)); document.Add(new StringField("group", value % 2 == 0 ? "a" : "b"));
        document.Add(new NumericField("multi", value)); document.Add(new NumericField("multi", value + 100)); writer.AddDocument(document);
    }
    private static void AssertFailure(SearchSessionFailureReason reason, Action action) => Assert.Equal(reason, Assert.Throws<SearchSessionException>(action).Reason);

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    { private DateTimeOffset _now = now; public override DateTimeOffset GetUtcNow() => _now; internal void Advance(TimeSpan duration) => _now += duration; }
}
