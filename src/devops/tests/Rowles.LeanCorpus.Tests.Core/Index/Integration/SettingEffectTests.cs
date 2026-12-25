using System.Text.Json;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>Each test changes one setting and checks the result that setting promises to change.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class SettingEffectTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public SettingEffectTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Theory(DisplayName = "Setting effect: The writer's scoring model is used by the handle's searches")]
    [InlineData(true, false, 7f)]
    [InlineData(true, true, 9f)]
    [InlineData(false, true, 9f)]
    [InlineData(false, false, 0f)]
    public void WriterSimilarity_ScoresHandleSearches(bool onWriter, bool onSearcher, float expected)
    {
        string path = NewPath($"similarity-{onWriter}-{onSearcher}");
        var writerConfig = new IndexWriterConfig { DurableCommits = false };
        if (onWriter)
            writerConfig.Similarity = new FixedSimilarity(7);
        var searcherConfig = new SearcherManagerConfig { RefreshInterval = TimeSpan.FromHours(1) };
        if (onSearcher)
            searcherConfig.SearcherConfig.Similarity = new FixedSimilarity(9);

        using var handle = LeanCorpusIndexHandle.Open(path, new LeanCorpusIndexOpenOptions
        {
            Creation = LeanCorpusIndexCreation.OpenOrCreate,
            WriterConfig = writerConfig,
            SearcherConfig = searcherConfig,
        });
        for (int commit = 0; commit < 2; commit++)
        {
            using (var operation = handle.EnterOperation())
            {
                operation.Writer.AddDocument(Document("fox"));
                operation.Commit(refresh: true);
            }

            // The second pass searches through a refreshed searcher, which must score the same way.
            using var lease = handle.AcquireSearcher();
            float score = Search(lease.Searcher, new TermQuery("body", "fox")).ScoreDocs[0].Score;
            if (expected > 0)
                Assert.Equal(expected, score);
            else
                Assert.InRange(score, 0.0001f, 2f);
        }

        // The caller's configuration is not changed by opening an index with it.
        Assert.Equal(onSearcher, searcherConfig.SearcherConfig.Similarity is FixedSimilarity);
    }

    [Theory(DisplayName = "Setting effect: IncludeExplain adds the best hit's explanation to slow query entries")]
    [InlineData(true)]
    [InlineData(false)]
    public void IncludeExplain_AddsAnExplanation(bool include)
    {
        string path = NewPath($"explain-{include}");
        Fill(path, commits: 1);
        var output = new StringWriter();
        float score;
        using (var log = new SlowQueryLog(0, output) { IncludeExplain = include })
        using (var searcher = new IndexSearcher(new MMapDirectory(path), new IndexSearcherConfig { SlowQueryLog = log }))
        {
            score = Search(searcher, new TermQuery("body", "fox")).ScoreDocs[0].Score;
            Search(searcher, new TermQuery("body", "absent"));
            Search(searcher, new PrefixQuery("body", "fo"));
        }

        JsonElement[] entries = [.. output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => JsonDocument.Parse(line).RootElement)];
        Assert.Equal(3, entries.Length);
        Assert.Equal(include, entries[0].TryGetProperty("Explanation", out var explanation));
        if (include)
            Assert.StartsWith(score.ToString("F4") + " = ", explanation.GetString(), StringComparison.Ordinal);
        Assert.False(entries[1].TryGetProperty("Explanation", out _));
        Assert.False(entries[2].TryGetProperty("Explanation", out _));
    }

    [Theory(DisplayName = "Setting effect: IncludeOrphans reports unused files without failing the check")]
    [InlineData(true)]
    [InlineData(false)]
    public void IncludeOrphans_ReportsUnusedFiles(bool include)
    {
        string path = NewPath($"orphans-{include}");
        Fill(path, commits: 1);
        string used = Directory.GetFiles(path, "*.dic").Single();
        File.Copy(used, Path.Combine(path, "seg_77.dic"));

        var result = IndexValidator.Check(new MMapDirectory(path), new IndexCheckOptions { IncludeOrphans = include });

        Assert.True(result.IsHealthy);
        string?[] orphans = [.. result.DetailedIssues.Where(static issue => issue.Code == IndexCheckIssueCodes.OrphanFile).Select(static issue => issue.FileName)];
        Assert.Equal(include ? ["seg_77.dic"] : [], orphans);
    }

    [Fact(DisplayName = "Setting effect: IncludeOrphans does not report segments kept for older commits")]
    public void IncludeOrphans_KeepsOlderCommitsOut()
    {
        string path = NewPath("orphans-kept");
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig
        {
            DurableCommits = false,
            MergePolicy = NoMergePolicy.Instance,
            DeletionPolicy = new KeepLastNCommitsPolicy(5),
        }))
        {
            for (int i = 0; i < 2; i++)
            {
                writer.AddDocument(Document("fox"));
                writer.Commit();
            }
            writer.ForceMerge(1);
            Assert.Equal(3, Directory.GetFiles(path, "*.seg").Length);
        }

        var result = IndexValidator.Check(new MMapDirectory(path), new IndexCheckOptions { IncludeOrphans = true });

        Assert.DoesNotContain(result.DetailedIssues, static issue => issue.Code == IndexCheckIssueCodes.OrphanFile);
    }

    #region Analysis

    [Theory(DisplayName = "Setting effect: StopWords replaces the default analyser's list")]
    [InlineData(false, 0, 1)]
    [InlineData(true, 1, 0)]
    public void StopWords_ReplaceTheDefaultList(bool custom, int theHits, int foxHits)
    {
        var config = new IndexWriterConfig { DurableCommits = false };
        if (custom)
            config.StopWords = ["fox"];

        AssertHits(NewPath($"stopwords-{custom}"), config, theHits, foxHits);
    }

    [Fact(DisplayName = "Setting effect: AnalyserInternCacheSize keeps the analyser's own stop words")]
    public void AnalyserInternCacheSize_KeepsTheAnalyser()
        => AssertHits(NewPath("intern"), new IndexWriterConfig
        {
            DurableCommits = false,
            DefaultAnalyser = new StandardAnalyser(stopWords: ["fox"]),
#pragma warning disable CS0618 // The ignored setting must stay accepted until 5.0.
            AnalyserInternCacheSize = 8192,
#pragma warning restore CS0618
        }, theHits: 1, foxHits: 0);

    private static void AssertHits(string path, IndexWriterConfig config, int theHits, int foxHits)
    {
        using (var writer = new IndexWriter(new MMapDirectory(path), config))
        {
            writer.AddDocument(Document("the fox runs"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(theHits, Search(searcher, new TermQuery("body", "the")).TotalHits);
        Assert.Equal(foxHits, Search(searcher, new TermQuery("body", "fox")).TotalHits);
        Assert.Equal(1, Search(searcher, new TermQuery("body", "runs")).TotalHits);
    }

    #endregion

    #region Limits

    [Theory(DisplayName = "Setting effect: MaxPendingMergeBytes holds back indexing while merges reserve that much")]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    [InlineData(0, false)]
    public void MaxPendingMergeBytes_HoldsBackIndexing(long limit, bool expected)
    {
        using var writer = new IndexWriter(new MMapDirectory(NewPath($"pending-{limit}")), new IndexWriterConfig
        {
            DurableCommits = false, MaxPendingMergeBytes = limit,
        });
        Assert.False(writer.ShouldThrottleForMerge());

        writer.ReservedMergeBytes = 1000;
        Assert.Equal(expected, writer.ShouldThrottleForMerge());
        writer.ReservedMergeBytes = 0;
    }

    [Fact(DisplayName = "Setting effect: MaxExactFacetBuckets refuses a facet with more values")]
    public void MaxExactFacetBuckets_RefusesMoreValues()
    {
        string path = NewPath("facets");
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { DurableCommits = false }))
        {
            foreach (string colour in new[] { "red", "green", "blue" })
            {
                var document = Document("fox");
                document.Add(new StringField("colour", colour));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var enough = new IndexSearcher(new MMapDirectory(path), new IndexSearcherConfig { MaxExactFacetBuckets = 3 });
        Assert.Equal(3, Assert.Single(enough.SearchWithFacets(new TermQuery("body", "fox"), 10, "colour").Facets).Buckets.Count);

        using var tooFew = new IndexSearcher(new MMapDirectory(path), new IndexSearcherConfig { MaxExactFacetBuckets = 2 });
        var error = Assert.Throws<InvalidOperationException>(() => tooFew.SearchWithFacets(new TermQuery("body", "fox"), 10, "colour"));
        Assert.Contains("more than 2 exact buckets", error.Message, StringComparison.Ordinal);
    }

    #endregion

    #region Checking

    [Theory(DisplayName = "Setting effect: Each deep check setting finds damage in its own files only")]
    [InlineData("*.fdt", IndexCheckIssueCodes.StoredFieldsReadFailure)]
    [InlineData("*.pos", IndexCheckIssueCodes.PostingsReadFailure)]
    public void DeepCheckSettings_FindTheirOwnDamage(string files, string expectedCode)
    {
        string path = NewPath("deep-" + files[2..]);
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { DurableCommits = false }))
        {
            for (int i = 0; i < 2000; i++)
                writer.AddDocument(Document($"fox word{i % 50} text{i}"));
            writer.Commit();
        }
        foreach (string file in Directory.GetFiles(path, files))
        {
            byte[] bytes = File.ReadAllBytes(file);
            // Stored fields get a few bytes inside one compressed block, which only reading the documents finds.
            (files == "*.fdt" ? bytes.AsSpan(bytes.Length / 2, 8) : bytes.AsSpan(bytes.Length / 4, bytes.Length / 2)).Fill(0xFF);
            File.WriteAllBytes(file, bytes);
        }

        Assert.Equal([], Codes(new IndexCheckOptions()));
        Assert.Equal(files == "*.fdt" ? [expectedCode] : [], Codes(new IndexCheckOptions { VerifyStoredFields = true }));
        Assert.Equal(files == "*.pos" ? [expectedCode] : [], Codes(new IndexCheckOptions { VerifyPostings = true }));

        Assert.Equal(IndexCompatibilityStatus.Compatible, IndexCompatibility.Check(new MMapDirectory(path)).Status);
        Assert.Equal(IndexCompatibilityStatus.Corrupt,
            IndexCompatibility.Check(new MMapDirectory(path), new IndexCompatibilityOptions { DeepValidation = true }).Status);

        string[] Codes(IndexCheckOptions options)
            => [.. IndexValidator.Check(new MMapDirectory(path), options).DetailedIssues.Select(static issue => issue.Code).Distinct()];
    }

    #endregion

    #region Searching

    [Theory(DisplayName = "Setting effect: ParallelSearch and MaxConcurrency decide how many segments are searched at once")]
    [InlineData(false, 4, 1)]
    [InlineData(true, 1, 1)]
    [InlineData(true, 2, 2)]
    [InlineData(true, 4, 4)]
    public void ParallelSearch_SearchesSegmentsTogether(bool parallel, int maxConcurrency, int expected)
    {
        string path = NewPath($"parallel-{parallel}-{maxConcurrency}");
        FillSegments(path, 8);
        var similarity = new ConcurrencySimilarity(expected);

        using var searcher = new IndexSearcher(new MMapDirectory(path), new IndexSearcherConfig
        {
            ParallelSearch = parallel, MaxConcurrency = maxConcurrency, Similarity = similarity,
        });

        // A single-term query always runs on one thread, so this one has two terms.
        var query = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "fox"), Occur.Must).Add(new TermQuery("body", "hen"), Occur.Should).Build();
        Assert.Equal(8, Search(searcher, query).TotalHits);
        Assert.Equal(expected, similarity.MostAtOnce);
    }

    [Theory(DisplayName = "Setting effect: EnableBlockMaxWand skips documents that cannot reach the top")]
    [InlineData(false)]
    [InlineData(true)]
    public void EnableBlockMaxWand_SkipsDocuments(bool enabled)
    {
        const int documents = 5000;
        string path = NewPath($"wand-{enabled}");
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { DurableCommits = false }))
        {
            for (int i = 0; i < documents; i++)
                writer.AddDocument(Document(i == 0 ? "fox fox fox fox hen hen hen hen" : "fox hen one two three four five six"));
            writer.Commit();
        }
        var similarity = new CountingSimilarity();
        using var searcher = new IndexSearcher(new MMapDirectory(path), new IndexSearcherConfig
        {
            EnableBlockMaxWand = enabled, Similarity = similarity,
        });

        var query = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "fox"), Occur.Should).Add(new TermQuery("body", "hen"), Occur.Should).Build();
        var result = searcher.Search(query, 1, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ScoreDocs[0].DocId);
        // Counting the hits scores both terms of every document again when the setting is on.
        int scored = similarity.Calls - (enabled ? 2 * documents : 0);
        if (enabled)
            Assert.InRange(scored, 1, documents / 2);
        else
            Assert.Equal(2 * documents, scored);
    }

    [Theory(DisplayName = "Setting effect: QueryCacheMaxEntries limits how many results are kept")]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public void QueryCacheMaxEntries_LimitsKeptResults(int entries, long hits)
    {
        string path = NewPath($"cache-{entries}");
        FillSegments(path, 1);
        var metrics = new DefaultMetricsCollector();
        using var searcher = new IndexSearcher(new MMapDirectory(path), new IndexSearcherConfig
        {
            EnableQueryCache = true, QueryCacheMaxEntries = entries, Metrics = metrics,
        });

        foreach (string word in new[] { "fox", "hen", "owl", "fox" })
            Search(searcher, new TermQuery("body", word));

        Assert.Equal(hits, metrics.GetSnapshot().CacheHits);
    }

    private static void FillSegments(string path, int segments)
    {
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig
        {
            DurableCommits = false, MergePolicy = NoMergePolicy.Instance,
        });
        for (int i = 0; i < segments; i++)
        {
            writer.AddDocument(Document("fox"));
            writer.Commit();
        }
    }

    #endregion

    #region Vector graphs

    [Theory(DisplayName = "Setting effect: HnswSeed and HnswBuildConfig change the graph that is written")]
    [InlineData(false)]
    [InlineData(true)]
    public void GraphSettings_ChangeTheGraph(bool merge)
    {
        byte[] seven = Graph("seed-7", new IndexWriterConfig { HnswSeed = 7 });

        Assert.Equal(seven, Graph("seed-7-again", new IndexWriterConfig { HnswSeed = 7 }));
        Assert.NotEqual(seven, Graph("seed-8", new IndexWriterConfig { HnswSeed = 8 }));
        Assert.True(Graph("small", new IndexWriterConfig
        {
            HnswSeed = 7, HnswBuildConfig = new Rowles.LeanCorpus.Codecs.Hnsw.HnswBuildConfig { M = 4, M0 = 8, EfConstruction = 100 },
        }).Length < seven.Length);

        byte[] Graph(string name, IndexWriterConfig config)
        {
            string path = NewPath($"graph-{merge}-{name}");
            WriteVectors(path, config, merge);
            return File.ReadAllBytes(Assert.Single(Directory.GetFiles(path, "*.vgr")));
        }
    }

    [Theory(DisplayName = "Setting effect: The vector checks find damage in their own files only")]
    [InlineData("*.vec", IndexCheckIssueCodes.VectorReadFailure)]
    [InlineData("*.vgr", IndexCheckIssueCodes.VectorGraphReadFailure)]
    public void VectorCheckSettings_FindTheirOwnDamage(string files, string expectedCode)
    {
        string path = NewPath("vector-check-" + files[2..]);
        // The graph check reads the vectors too, so damaged vectors are tested without a graph.
        WriteVectors(path, new IndexWriterConfig(), merge: false, graph: files == "*.vgr");
        string file = Assert.Single(Directory.GetFiles(path, files));
        byte[] bytes = File.ReadAllBytes(file);
        if (files == "*.vec")
        {
            // The format byte follows the vector count and dimension, and the basic check does not read it.
            byte[] countAndDimension = [.. BitConverter.GetBytes(400), .. BitConverter.GetBytes(8)];
            bytes[bytes.AsSpan().IndexOf(countAndDimension) + countAndDimension.Length] = 99;
        }
        else
        {
            bytes.AsSpan(bytes.Length / 4, bytes.Length / 2).Fill(0xFF);
        }
        File.WriteAllBytes(file, bytes);

        Assert.Equal([], Codes(new IndexCheckOptions()));
        Assert.Equal(files == "*.vgr" ? [expectedCode] : [], Codes(new IndexCheckOptions { VerifyHnsw = true }));
        Assert.Equal(files == "*.vec" ? [expectedCode] : [], Codes(new IndexCheckOptions { VerifyVectors = true }));

        string[] Codes(IndexCheckOptions options)
            => [.. IndexValidator.Check(new MMapDirectory(path), options).DetailedIssues.Select(static issue => issue.Code).Distinct()];
    }

    [Fact(DisplayName = "Setting effect: IncludeOptionalSidecars leaves optional files out of the check")]
    public void IncludeOptionalSidecars_LeavesOptionalFilesOut()
    {
        string path = NewPath("sidecars");
        WriteVectors(path, new IndexWriterConfig(), merge: false);

        int all = IndexValidator.Check(new MMapDirectory(path)).FilesChecked;
        int required = IndexValidator.Check(new MMapDirectory(path), new IndexCheckOptions { IncludeOptionalSidecars = false }).FilesChecked;

        Assert.InRange(required, 1, all - 1);
    }

    private static void WriteVectors(string path, IndexWriterConfig config, bool merge, bool graph = true)
    {
        config.DurableCommits = false;
        config.BuildHnswOnFlush = graph;
        config.MergePolicy = NoMergePolicy.Instance;
        var random = new Random(3); // NOSONAR: a fixed seed keeps the vectors the same in every index.
        using var writer = new IndexWriter(new MMapDirectory(path), config);
        for (int i = 0; i < 400; i++)
        {
            float[] vector = [.. Enumerable.Range(0, 8).Select(_ => (float)random.NextDouble() + 0.01f)];
            var document = Document("fox");
            document.Add(new VectorField("vector", vector));
            writer.AddDocument(document);
            if (merge && i == 199)
                writer.Commit();
        }
        writer.Commit();
        if (merge)
            writer.ForceMerge(1);
    }

    #endregion

    private string NewPath(string name)
    {
        string path = Path.Combine(_fixture.Path, $"setting-{name}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Fill(string path, int commits)
    {
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { DurableCommits = false });
        for (int i = 0; i < commits; i++)
        {
            writer.AddDocument(Document("fox"));
            writer.Commit();
        }
    }

    private static TopDocs Search(IndexSearcher searcher, Query query)
        => searcher.Search(query, 10, TestContext.Current.CancellationToken);

    private sealed class FixedSimilarity(float score) : ISimilarity
    {
        public float Score(int termFreq, int docLength, float avgDocLength, int totalDocCount, int docFreq) => score;

        public (float Factor1, float Factor2) PrecomputeFactors(int totalDocCount, int docFreq, float avgDocLength) => (score, 0);

        public float ScorePrecomputed(float factor1, float factor2, float termFreq, int docLength) => score;
    }

    // Holds every scorer until the expected number score together, then records the most seen at once.
    private sealed class ConcurrencySimilarity(int expected) : ISimilarity
    {
        private int _scoring;
        private int _most;

        public int MostAtOnce => Volatile.Read(ref _most);

        public float Score(int termFreq, int docLength, float avgDocLength, int totalDocCount, int docFreq) => ScorePrecomputed(1, 0, termFreq, docLength);

        public (float Factor1, float Factor2) PrecomputeFactors(int totalDocCount, int docFreq, float avgDocLength) => (1, 0);

        public float ScorePrecomputed(float factor1, float factor2, float termFreq, int docLength)
        {
            int now = Interlocked.Increment(ref _scoring);
            int seen;
            while (now > (seen = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, now, seen) != seen)
            {
            }
            SpinWait.SpinUntil(() => MostAtOnce >= expected, TimeSpan.FromSeconds(10));
            Thread.Sleep(20); // Long enough for one scorer too many to be seen.
            Interlocked.Decrement(ref _scoring);
            return 1;
        }
    }

    private sealed class CountingSimilarity : ISimilarity
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public float Score(int termFreq, int docLength, float avgDocLength, int totalDocCount, int docFreq)
        {
            Interlocked.Increment(ref _calls);
            return Bm25Similarity.Instance.Score(termFreq, docLength, avgDocLength, totalDocCount, docFreq);
        }

        public (float Factor1, float Factor2) PrecomputeFactors(int totalDocCount, int docFreq, float avgDocLength)
            => Bm25Similarity.Instance.PrecomputeFactors(totalDocCount, docFreq, avgDocLength);

        public float ScorePrecomputed(float factor1, float factor2, float termFreq, int docLength)
        {
            Interlocked.Increment(ref _calls);
            return Bm25Similarity.Instance.ScorePrecomputed(factor1, factor2, termFreq, docLength);
        }
    }

    private static LeanDocument Document(string body)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", body));
        return document;
    }
}
