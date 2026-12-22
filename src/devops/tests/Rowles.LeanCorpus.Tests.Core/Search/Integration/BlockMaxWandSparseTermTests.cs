using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Block-max WAND returns the same top documents for terms that are missing from many documents.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class BlockMaxWandSparseTermTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public BlockMaxWandSparseTermTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Theory(DisplayName = "Block-max WAND: The best document is found wherever it is, however sparse the terms are")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public void BestDocument_IsFound(int every)
    {
        const int documents = 6000;
        foreach (int best in new[] { 0, 600, 1500, 3000, 4500, 5990 })
        {
            string path = NewPath($"best-{every}-{best}");
            // The good documents at the start raise the score that later blocks must beat.
            Write(path, documents, id => id == best
                ? "fox fox fox fox hen hen hen hen"
                : id < 12 ? "fox fox hen hen one two three four"
                : (id % every == 0 ? "fox " : "") + (id % (every + 1) == 0 ? "hen " : "") + "one two three four five six");

            AssertSameTop(path, 1);
            AssertSameTop(path, 10);
        }
    }

    [Fact(DisplayName = "Block-max WAND: Random indexes give the same top documents with it on and off")]
    public void RandomIndexes_GiveTheSameTop()
    {
        for (int seed = 0; seed < 12; seed++)
        {
            var random = new Random(seed); // NOSONAR: a fixed seed keeps the test repeatable.
            double fox = random.NextDouble(), hen = random.NextDouble() * 0.3;
            string path = NewPath($"random-{seed}");
            Write(path, 3000, _ => string.Join(' ', Enumerable.Range(0, random.Next(1, 30)).Select(_ =>
                random.NextDouble() < fox * 0.2 ? "fox" : random.NextDouble() < hen * 0.2 ? "hen" : "other")));

            foreach (int topN in new[] { 1, 10, 100 })
                AssertSameTop(path, topN);
        }
    }

    [Fact(DisplayName = "Block-max WAND: A slightly shorter document is found when the stored length rounds up")]
    public void RoundedLength_DoesNotHideADocument()
    {
        string path = NewPath("rounding");
        Write(path, 2000, id => "fox hen" + string.Concat(Enumerable.Repeat(" other", id switch { 0 => 39, 1500 => 38, _ => 60 })));

        AssertSameTop(path, 1);
    }

    [Fact(DisplayName = "Block-max WAND: A field boost can lift a document into the top")]
    public void FieldBoost_LiftsADocument()
    {
        string path = NewPath("boost");
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { DurableCommits = false }))
        {
            for (int id = 0; id < 2000; id++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", id < 12 ? "fox fox hen hen" : "fox hen one two", stored: false, boost: id == 1500 ? 50f : 1f));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        AssertSameTop(path, 1);
    }

    public static TheoryData<string> Models => new()
    {
        "bm25+", "bm25l", "tfidf", "tfidf-augmented", "tfidf-pivoted", "tfidf-double", "dirichlet", "jelinek-mercer", "absolute-discounting",
    };

    [Theory(DisplayName = "Block-max WAND: Every built-in scoring model gives the same top documents with it on and off")]
    [MemberData(nameof(Models))]
    public void EveryScoringModel_GivesTheSameTop(string model)
    {
        ISimilarity similarity = model switch
        {
            "bm25+" => new Bm25PlusSimilarity(),
            "bm25l" => new Bm25LSimilarity(),
            "tfidf" => TfIdfSimilarity.Instance,
            "tfidf-augmented" => new TfIdfAugmentedSimilarity(),
            "tfidf-pivoted" => new TfIdfPivotedSimilarity(),
            "tfidf-double" => new TfIdfDoubleNormSimilarity(),
            "dirichlet" => new DirichletSimilarity(),
            "jelinek-mercer" => new LMJelinekMercerSimilarity(),
            _ => new LMAbsoluteDiscountingSimilarity(),
        };
        // Language models score a match below zero, so a document with one of the terms can beat one with both.
        string path = NewPath("model-" + model);
        Write(path, 3000, id => id % 2 == 0
            ? "fox hen" + string.Concat(Enumerable.Repeat(" other", 20 + id % 7))
            : id < 40 ? "hen other other"
            : id > 1000 && id % 101 == 0 ? "fox fox fox" : "hen" + string.Concat(Enumerable.Repeat(" other", 30)));

        foreach (int topN in new[] { 1, 10, 100 })
            AssertSameTop(path, topN, similarity);
    }

    private static void AssertSameTop(string path, int topN, ISimilarity? similarity = null)
    {
        var query = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "fox"), Occur.Should).Add(new TermQuery("body", "hen"), Occur.Should).Build();
        using var plain = new IndexSearcher(new MMapDirectory(path), Config(false));
        using var wand = new IndexSearcher(new MMapDirectory(path), Config(true));

        var expected = plain.Search(query, topN, TestContext.Current.CancellationToken);
        var actual = wand.Search(query, topN, TestContext.Current.CancellationToken);

        Assert.Equal(expected.TotalHits, actual.TotalHits);
        Assert.Equal(expected.ScoreDocs, actual.ScoreDocs);

        IndexSearcherConfig Config(bool wand) => new() { EnableBlockMaxWand = wand, Similarity = similarity ?? Bm25Similarity.Instance };
    }

    private string NewPath(string name)
    {
        string path = Path.Combine(_fixture.Path, $"wand-{name}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Write(string path, int documents, Func<int, string> body)
    {
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { DurableCommits = false });
        for (int id = 0; id < documents; id++)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", body(id), stored: false));
            writer.AddDocument(document);
        }
        writer.Commit();
    }
}
