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

    private static LeanDocument Document(string body)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", body));
        return document;
    }
}
