using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Ranking;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// The result cache may save work, but never change an answer: a cached result belongs to one searcher, one ranking
/// and one complete run, and no caller can change it.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class QueryCacheReuseTests : IDisposable
{
    private readonly TestDirectoryFixture _fixture = new();
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--)
            _open[i].Dispose();
        _fixture.Dispose();
    }

    #region Searchers and indexes

    [Fact(DisplayName = "Result cache: An old searcher that finishes after a refresh does not answer for the new one")]
    public void OldSearcher_DoesNotAnswerForTheNewOne()
    {
        var directory = CreateIndex("index", "fox", "fox");
        var manager = Manage(directory, new IndexSearcherConfig { EnableQueryCache = true });
        var query = new TermQuery("body", "fox");
        using var old = manager.AcquireLease();
        Add(directory, "fox");
        Assert.True(manager.MaybeRefresh());

        Assert.Equal(2, old.Searcher.Search(query, 10).TotalHits);
        using var current = manager.AcquireLease();
        Assert.Equal(3, current.Searcher.Search(query, 10).TotalHits);
        Assert.Equal(2, old.Searcher.Search(query, 10).TotalHits);
        Assert.Equal(3, current.Searcher.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(2, old.Searcher.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Result cache: Two indexes opened with one configuration keep their own results")]
    public void OneConfiguration_TwoIndexes_KeepTheirOwnResults()
    {
        var config = new IndexSearcherConfig { EnableQueryCache = true };
        var first = CreateIndex("first", "fox");
        var second = CreateIndex("second", "fox", "fox");
        var firstManager = Manage(first, config);
        var secondManager = Manage(second, config);
        var direct = Keep(new IndexSearcher(CreateIndex("third", "fox", "fox", "fox"), config));
        Add(first, "bird");
        Assert.True(firstManager.MaybeRefresh());
        var query = new TermQuery("body", "fox");

        for (int round = 0; round < 2; round++)
        {
            Assert.Equal(1, firstManager.UsingSearcher(searcher => searcher.Search(query, 10).TotalHits));
            Assert.Equal(2, secondManager.UsingSearcher(searcher => searcher.Search(query, 10).TotalHits));
            Assert.Equal(3, direct.Search(query, 10).TotalHits);
        }

        var caches = new[] { firstManager.UsingSearcher(searcher => searcher.Cache), secondManager.UsingSearcher(searcher => searcher.Cache), direct.Cache };
        Assert.Equal(3, caches.Distinct().Count());
        Assert.All(caches, cache => Assert.Equal((1L, 1L, 1), (cache!.Hits, cache.Misses, cache.Count)));
    }

    [Fact(DisplayName = "Result cache: A refresh with new content drops the old results and keeps the counters")]
    public void Refresh_DropsOldResults()
    {
        var directory = CreateIndex("index", "fox");
        var manager = Manage(directory, new IndexSearcherConfig { EnableQueryCache = true });
        var query = new TermQuery("body", "fox");
        manager.UsingSearcher(searcher => (searcher.Search(query, 10), searcher.Search(query, 10)));
        var cache = manager.UsingSearcher(searcher => searcher.Cache!);
        Assert.Equal((1L, 1L, 1), (cache.Hits, cache.Misses, cache.Count));

        Add(directory, "fox");
        Assert.True(manager.MaybeRefresh());

        Assert.Same(cache, manager.UsingSearcher(searcher => searcher.Cache));
        Assert.Equal((1L, 1L, 0), (cache.Hits, cache.Misses, cache.Count));
        Assert.Equal(2, manager.UsingSearcher(searcher => searcher.Search(query, 10).TotalHits));
        Assert.Equal((1L, 2L, 1), (cache.Hits, cache.Misses, cache.Count));
    }

    [Fact(DisplayName = "Result cache: Searches during refreshes always see their own searcher's documents")]
    public async Task SearchesDuringRefreshes_SeeTheirOwnDocuments()
    {
        var directory = CreateIndex("index", "fox");
        var manager = Manage(directory, new IndexSearcherConfig { EnableQueryCache = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var searches = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            do
            {
                using var lease = manager.AcquireLease();
                int all = lease.Searcher.Search(new MatchAllDocsQuery(), 1).TotalHits;
                for (int topN = 1; topN < 4; topN++)
                    Assert.Equal((all, all), (lease.Searcher.Stats.TotalDocCount, lease.Searcher.Search(new TermQuery("body", "fox"), topN).TotalHits));
            }
            while (!stop.IsCancellationRequested);
        }, TestContext.Current.CancellationToken)).ToArray();

        for (int commit = 0; commit < 15; commit++)
        {
            Add(directory, "fox");
            await manager.MaybeRefreshAsync(TestContext.Current.CancellationToken);
        }

        await stop.CancelAsync();
        await Task.WhenAll(searches);
        Assert.Equal(16, manager.UsingSearcher(searcher => searcher.Search(new TermQuery("body", "fox"), 1).TotalHits));
    }

    #endregion

    #region Results

    [Fact(DisplayName = "Result cache: Changing a returned result does not change the cached one")]
    public void ReturnedResult_CanBeChanged()
    {
        var searcher = Keep(new IndexSearcher(CreateIndex("index", "fox", "fox fox", "bird"), new IndexSearcherConfig { EnableQueryCache = true }));
        var query = new TermQuery("body", "fox");
        var first = searcher.Search(query, 10);
        ScoreDoc[] expected = [.. first.ScoreDocs];
        Assert.Equal(2, expected.Length);

        Array.Clear(first.ScoreDocs);
        var second = searcher.Search(query, 10);
        Assert.Equal(expected, second.ScoreDocs);
        Array.Clear(second.ScoreDocs);

        Assert.Equal(expected, searcher.Search(query, 10).ScoreDocs);
        Assert.Equal(2, searcher.Cache!.Hits);
    }

    [Fact(DisplayName = "Result cache: One result stored by many threads at once counts once")]
    public void SameResult_StoredAtOnce_CountsOnce()
    {
        for (int round = 0; round < 200; round++)
        {
            var cache = new QueryCache(8);
            using var start = new Barrier(4);
            Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ =>
            {
                start.SignalAndWait(TimeSpan.FromSeconds(1));
                cache.Put(new TermQuery("body", "fox"), 10, TopDocs.Empty);
            });
            Assert.Equal(1, cache.Count);
        }
    }

    [Fact(DisplayName = "Result cache: Going over the limit empties the cache, and it fills again")]
    public void OverTheLimit_EmptiesAndRefills()
    {
        var cache = new QueryCache(3);
        for (int term = 0; term < 3; term++)
            cache.Put(new TermQuery("body", $"{term}"), 10, new TopDocs(term, []));
        Assert.Equal(3, cache.Count);
        Assert.Equal([0, 1, 2], Enumerable.Range(0, 3).Select(term => cache.TryGet(new TermQuery("body", $"{term}"), 10)!.TotalHits));

        cache.Put(new TermQuery("body", "3"), 10, TopDocs.Empty);
        Assert.Equal(0, cache.Count);
        Assert.Null(cache.TryGet(new TermQuery("body", "0"), 10));

        cache.Put(new TermQuery("body", "4"), 10, new TopDocs(4, []));
        Assert.Equal(1, cache.Count);
        Assert.Equal(4, cache.TryGet(new TermQuery("body", "4"), 10)!.TotalHits);
    }

    [Fact(DisplayName = "Result cache: Invalidating it releases the results and keeps the counters")]
    public void Invalidate_ReleasesResults()
    {
        var cache = new QueryCache(8);
        cache.Put(new TermQuery("body", "fox"), 10, TopDocs.Empty);
        Assert.NotNull(cache.TryGet(new TermQuery("body", "fox"), 10));

        cache.Invalidate();

        Assert.Equal(0, cache.Count);
        Assert.Null(cache.TryGet(new TermQuery("body", "fox"), 10));
        Assert.Equal((1L, 1L), (cache.Hits, cache.Misses));
    }

    #endregion

    #region Ranking

    [Fact(DisplayName = "Result cache: A ranked answer that ran out of time is not reused")]
    public void TimedOutRanking_IsNotReused()
    {
        var searcher = Ranked();
        var source = new SlowOnceSource();
        var pipeline = new RankingPipeline([new ScoreFunctionStage("slow", source, RankingScoreCombination.Replace, 10, TimeSpan.FromSeconds(1))]);

        var first = Rank(searcher, pipeline);
        var second = Rank(searcher, pipeline);
        var third = Rank(searcher, pipeline);

        Assert.True(first.IsPartial);
        Assert.False(second.IsPartial);
        Assert.False(third.IsPartial);
        Assert.Equal([2, 1, 0], second.TopDocs.ScoreDocs.Select(hit => hit.DocId));
        Assert.Equal(second.TopDocs.ScoreDocs, third.TopDocs.ScoreDocs);
        Assert.Equal(6, source.Calls); // The third answer came from the cache.
    }

    [Fact(DisplayName = "Result cache: Rules that pin or boost other documents have their own answers")]
    public void Rules_WithOtherDocuments_HaveTheirOwnAnswers()
    {
        var searcher = Ranked();
        foreach (int document in new[] { 0, 1, 2, 0 })
        {
            Assert.Equal(document, Rank(searcher, rules: Rules(new PinQueryRuleAction(new Dictionary<int, int> { [document] = 1 }))).TopDocs.ScoreDocs[0].DocId);
            Assert.Equal(document, Rank(searcher, rules: Rules(new ScoreQueryRuleAction([document], 100f))).TopDocs.ScoreDocs[0].DocId);
            Assert.Equal(document, Rank(searcher, rules: Rules(new ScoreQueryRuleAction([document], 1f), new ScoreQueryRuleAction([document], 50f))).TopDocs.ScoreDocs[0].DocId);
        }

        Assert.Equal(0, Rank(searcher, rules: Rules(new PinQueryRuleAction(new Dictionary<int, int> { [0] = 1 }))).TopDocs.ScoreDocs[0].DocId);
        Assert.Equal(0, Rank(searcher, rules: Rules(new PinQueryRuleAction(new Dictionary<int, int> { [0] = 2 }))).TopDocs.ScoreDocs[1].DocId);
    }

    [Fact(DisplayName = "Ranking rules: The fingerprint covers everything a rule does")]
    public void RuleFingerprint_CoversTheWholeRule()
    {
        QueryRuleSet[] sets =
        [
            Rules(),
            Rules(new ScoreQueryRuleAction([1], 2f)),
            Rules(new ScoreQueryRuleAction([2], 2f)),
            Rules(new ScoreQueryRuleAction([1, 2], 2f)),
            Rules(new ScoreQueryRuleAction([12], 2f)),
            Rules(new ScoreQueryRuleAction([1], 3f)),
            Rules(new PinQueryRuleAction(new Dictionary<int, int> { [1] = 2 })),
            Rules(new PinQueryRuleAction(new Dictionary<int, int> { [2] = 1 })),
            Rules(new FilterQueryRuleAction(new TermQuery("body", "a"))),
            Rules(new FilterQueryRuleAction(new TermQuery("body", "b"))),
            new([new QueryRule("rule", 1, new QueryRuleMatch(requiredValues: new Dictionary<string, string> { ["shop"] = "a" }), [])]),
            new([new QueryRule("rule", 1, new QueryRuleMatch(requiredValues: new Dictionary<string, string> { ["shop"] = "b" }), [])]),
            new([new QueryRule("rule", 1, new QueryRuleMatch(requiredTags: ["a", "b"]), [])]),
            new([new QueryRule("rule", 1, new QueryRuleMatch(requiredTags: ["a,b"]), [])]),
            new([new QueryRule("rule", 1, new QueryRuleMatch(profileName: "a"), [])]),
            new([new QueryRule("rule", 1, new QueryRuleMatch(locale: "a"), [])]),
            new([new QueryRule("rule", 1, new QueryRuleMatch(locale: ""), [])]),
            new([new QueryRule("rule", 1, new QueryRuleMatch("a"), [])]),
            new([new QueryRule("rule", 2, new QueryRuleMatch(), [])]),
            new([new QueryRule("rule", 1, new QueryRuleMatch(), [], enabled: false)]),
            new([new QueryRule("rule", 1, new QueryRuleMatch(), [], startsAt: DateTimeOffset.UnixEpoch)]),
            new([new QueryRule("rule", 1, new QueryRuleMatch(), [], endsAt: DateTimeOffset.UnixEpoch)]),
        ];

        Assert.Equal(sets.Length, sets.Select(set => set.Fingerprint).Distinct().Count());
        Assert.Equal(Rules(new ScoreQueryRuleAction([1], 2f)).Fingerprint, Rules(new ScoreQueryRuleAction([1], 2f)).Fingerprint);
        Assert.Equal(Rules(new PinQueryRuleAction(new Dictionary<int, int> { [1] = 2 })).Fingerprint, Rules(new PinQueryRuleAction(new Dictionary<int, int> { [1] = 2 })).Fingerprint);
    }

    [Fact(DisplayName = "Ranking rules: The fingerprint is the same in every culture")]
    public void RuleFingerprint_IsTheSameInEveryCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            string[] fingerprints = [.. new[] { "", "de-DE", "ar-SA" }.Select(name =>
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
                var rules = new QueryRuleSet([new QueryRule("rule", -1, new QueryRuleMatch(), [new ScoreQueryRuleAction([1], 2.5f)], startsAt: DateTimeOffset.UnixEpoch)]);
                return rules.Fingerprint + new RankingPipeline([new QueryRescorerStage("rescore", new QueryRescorer(new TermQuery("body", "a"), 0.5f), 10)]).Fingerprint;
            })];
            Assert.Single(fingerprints.Distinct());
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact(DisplayName = "Result cache: Requests that match other rules have their own answers")]
    public void Requests_ThatMatchOtherRules_HaveTheirOwnAnswers()
    {
        var searcher = Ranked();
        var rules = new QueryRuleSet(new[] { 0, 1, 2 }.Select(document =>
            new QueryRule($"rule {document}", 1, new QueryRuleMatch(requiredTags: [$"{document}"]), [new ScoreQueryRuleAction([document], 100f)])));
        foreach (int document in new[] { 0, 1, 2, 0 })
        {
            var context = new RankingRequestContext(tags: [$"{document}"]);
            var result = searcher.Search(new RankingSearchRequest(new TermQuery("body", "fox"), 3, new RankingProfile("web", "1"), rules, context));
            Assert.Equal(document, result.TopDocs.ScoreDocs[0].DocId);
        }
    }

    [Fact(DisplayName = "Ranking rules: Changing a list after building a rule does not change the rule")]
    public void Rule_KeepsItsOwnDocuments()
    {
        var searcher = Ranked();
        List<int> boosted = [0];
        var pinned = new Dictionary<int, int> { [2] = 1 };
        var boost = Rules(new ScoreQueryRuleAction(boosted, 100f));
        var pin = Rules(new PinQueryRuleAction(pinned));
        boosted[0] = 1;
        pinned.Clear();

        Assert.Equal(0, Rank(searcher, rules: boost).TopDocs.ScoreDocs[0].DocId);
        Assert.Equal(2, Rank(searcher, rules: pin).TopDocs.ScoreDocs[0].DocId);
    }

    [Fact(DisplayName = "Result cache: Rescorers with other queries have their own answers")]
    public void Rescorers_HaveTheirOwnAnswers()
    {
        var searcher = Ranked();
        foreach (var (term, document) in new[] { ("a", 0), ("b", 1), ("c", 2), ("a", 0) })
        {
            // A term range is told apart by its hash code only, so its ranking identity cannot name its bounds.
            Assert.Equal(document, Rank(searcher, Rescoring(new TermQuery("body", term))).TopDocs.ScoreDocs[0].DocId);
            Assert.Equal(document, Rank(searcher, Rescoring(new TermRangeQuery("body", term, term))).TopDocs.ScoreDocs[0].DocId);
        }

        Assert.NotEqual(Rescoring(new TermQuery("body", "a")).Fingerprint, Rescoring(new TermQuery("body", "b")).Fingerprint);
        long misses = searcher.Cache!.Misses;
        Rank(searcher, Rescoring(new TermRangeQuery("body", "a", "a")));
        Assert.Equal(misses, searcher.Cache.Misses); // Equal pipelines share an answer.

        static RankingPipeline Rescoring(Query query) => new([new QueryRescorerStage("rescore", new QueryRescorer(query, 0f, 1f), 10)]);
    }

    [Fact(DisplayName = "Result cache: Rescorers of another class have their own answers")]
    public void CustomRescorers_HaveTheirOwnAnswers()
    {
        var searcher = Ranked();
        var query = new TermQuery("body", "c");
        var pipelines = new[] { new QueryRescorer(query), new BonusRescorer(query, 5), new BonusRescorer(query, 7) }
            .Select(rescorer => new RankingPipeline([new QueryRescorerStage("rescore", rescorer, 10)])).ToArray();

        for (int round = 0; round < 2; round++)
        {
            float[] best = [.. pipelines.Select(pipeline => Rank(searcher, pipeline).TopDocs.ScoreDocs[0].Score)];
            Assert.InRange(best[0], 0, 4);
            Assert.Equal([5, 7], best[1..]);
        }

        Assert.NotEqual(pipelines[0].Fingerprint, pipelines[1].Fingerprint);
    }

    [Fact(DisplayName = "Result cache: The application's own identity separates answers")]
    public void SafeCacheIdentity_SeparatesAnswers()
    {
        var searcher = Ranked();
        string[] identities = [.. new[] { null, "", "a", "b", "a" }.Select(identity => searcher.Search(new RankingSearchRequest(
            new TermQuery("body", "fox"), 3, new RankingProfile("web", "1"), context: new RankingRequestContext(safeCacheIdentity: identity))).CompatibilityIdentity)];

        Assert.Equal(4, identities.Distinct().Count());
        Assert.Equal(identities[2], identities[4]);
    }

    [Fact(DisplayName = "Result cache: Score sources with the same description have their own answers")]
    public void Sources_HaveTheirOwnAnswers()
    {
        var searcher = Ranked();
        foreach (int document in new[] { 0, 1, 2, 0 })
        {
            var pipeline = new RankingPipeline([new ScoreFunctionStage("source", new FavouriteSource(document), RankingScoreCombination.Replace, 10)]);
            Assert.Equal(document, Rank(searcher, pipeline).TopDocs.ScoreDocs[0].DocId);
            Assert.Equal(document, Rank(searcher, pipeline).TopDocs.ScoreDocs[0].DocId);
        }
    }

    [Fact(DisplayName = "Result cache: A changed ranking stage gives a new answer")]
    public void ChangedStage_GivesANewAnswer()
    {
        var searcher = Ranked();
        RankingStage[] stages =
        [
            new ScoreFunctionStage("stage", DoubleValuesSource.Constant(2), RankingScoreCombination.Replace, 10),
            new ScoreFunctionStage("stage", DoubleValuesSource.Constant(3), RankingScoreCombination.Replace, 10),
            new ScoreFunctionStage("stage", DoubleValuesSource.Constant(3), RankingScoreCombination.Multiply, 10),
            new ScoreFunctionStage("stage", DoubleValuesSource.Constant(3), RankingScoreCombination.Replace, 9),
            new ScoreFunctionStage("stage", DoubleValuesSource.Constant(3), RankingScoreCombination.Replace, 9, TimeSpan.FromMinutes(1)),
            new QueryRescorerStage("stage", new QueryRescorer(new TermQuery("body", "a"), 1f, 1f), 10),
            new QueryRescorerStage("stage", new QueryRescorer(new TermQuery("body", "a"), 1f, 2f), 10),
            new QueryRescorerStage("stage", new QueryRescorer(new TermQuery("body", "a"), 2f, 1f), 10),
        ];

        long misses = searcher.Cache!.Misses;
        var plain = Keep(new IndexSearcher(_index!));
        foreach (var stage in stages)
        {
            var expected = Rank(plain, new RankingPipeline([stage])).TopDocs.ScoreDocs;
            Assert.Equal(expected, Rank(searcher, new RankingPipeline([stage])).TopDocs.ScoreDocs);
            Assert.True(searcher.Cache.Misses > misses);
            misses = searcher.Cache.Misses;
            Assert.Equal(expected, Rank(searcher, new RankingPipeline([stage])).TopDocs.ScoreDocs);
            Assert.Equal(misses, searcher.Cache.Misses);
        }
    }

    private MMapDirectory? _index;

    private IndexSearcher Ranked()
    {
        _index = CreateIndex("ranked", "fox a", "fox b", "fox c");
        return Keep(new IndexSearcher(_index, new IndexSearcherConfig { EnableQueryCache = true }));
    }

    private static RankingSearchResult Rank(IndexSearcher searcher, RankingPipeline? pipeline = null, QueryRuleSet? rules = null)
        => searcher.Search(new RankingSearchRequest(new TermQuery("body", "fox"), 3, new RankingProfile("web", "1", pipeline), rules));

    private static QueryRuleSet Rules(params QueryRuleAction[] actions) => new([new QueryRule("rule", 1, new QueryRuleMatch(), actions)]);

    /// <summary>Scores documents by number, and takes longer than the stage allows the first time.</summary>
    private sealed class SlowOnceSource : DoubleValuesSource
    {
        internal int Calls { get; private set; }

        public override bool NeedsScores => false;

        public override bool TryGetValue(IndexSearcher searcher, int docId, double score, out double value)
        {
            if (Calls++ == 0)
                Thread.Sleep(1_200);
            value = docId + 1;
            return true;
        }
    }

    /// <summary>Gives every document that the second query finds the same score.</summary>
    private sealed class BonusRescorer(Query query, float bonus) : QueryRescorer(query)
    {
        protected override float Combine(float firstPassScore, bool secondPassMatches, float secondPassScore) => secondPassMatches ? bonus : 0;
    }

    /// <summary>Prefers one document, and does not say which when described.</summary>
    private sealed class FavouriteSource(int document) : DoubleValuesSource
    {
        public override bool NeedsScores => false;

        public override bool TryGetValue(IndexSearcher searcher, int docId, double score, out double value)
        {
            value = docId == document ? 2 : 1;
            return true;
        }
    }

    #endregion

    #region Helpers

    private T Keep<T>(T value) where T : IDisposable
    {
        _open.Add(value);
        return value;
    }

    private SearcherManager Manage(MMapDirectory directory, IndexSearcherConfig config)
        => Keep(new SearcherManager(directory, new SearcherManagerConfig { RefreshInterval = TimeSpan.FromHours(1), SearcherConfig = config }));

    private MMapDirectory CreateIndex(string name, params string[] bodies)
    {
        string path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        var directory = Keep(new MMapDirectory(path));
        Add(directory, bodies);
        return directory;
    }

    private static void Add(MMapDirectory directory, params string[] bodies)
    {
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        foreach (string body in bodies)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", body));
            writer.AddDocument(document);
        }
        writer.Commit();
    }

    #endregion
}
