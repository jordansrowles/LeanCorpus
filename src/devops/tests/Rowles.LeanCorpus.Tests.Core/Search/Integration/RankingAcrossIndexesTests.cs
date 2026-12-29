using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>
/// Queries that rank over a whole index, checked against rankings worked out here, in one index and in several.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class RankingAcrossIndexesTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "ranking_across_");
    private readonly List<IDisposable> _open = [];

    public RankingAcrossIndexesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var item in Enumerable.Reverse(_open))
            item.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    #region Combined rankings

    [Theory(DisplayName = "Combined rankings: every page is part of one ranking, in one index and in several")]
    [InlineData(1, 60, 1000)]
    [InlineData(2, 1, 1000)]
    [InlineData(3, 60, 5)]
    [InlineData(4, 7, 1)]
    public void Fusion_EveryPage_IsPartOfOneRanking(int seed, int k, int window)
    {
        var numbers = Numbers(seed, 90);
        var expected = Fuse(numbers, k, window);
        var query = Fusion(k, window);

        using var single = Search(numbers, 1);
        foreach (int count in new[] { 1, 2, 5, 17, 90 })
            AssertPage(expected, count, single.Search(query, count));
        Assert.Equal(expected.Length, single.Count(query));
        foreach (int parts in new[] { 1, 2, 5 })
        {
            var several = SearchSeveral(numbers, parts);
            foreach (int count in new[] { 1, 2, 5, 17, 90 })
                AssertPage(expected, count, several.Search(query, count));
            var after = expected[3];
            Assert.Equal(expected.Skip(4).Take(6), several.SearchAfter(after, query, 6).ScoreDocs);
            Assert.Equal(expected.Select(static hit => hit.DocId).Order().Take(8),
                several.Search(query, 8, SortField.DocId).ScoreDocs.Select(static hit => hit.DocId));
            Assert.Equal(expected.Length, several.SearchWithFacets(query, 1, "kind").Facets.Single().Buckets.Single().Count);
        }
    }

    [Theory(DisplayName = "Combined rankings: turning the pages finds every document once, whatever the boost")]
    [InlineData(1f)]
    [InlineData(0f)]
    [InlineData(-2f)]
    public void Fusion_Boost_KeepsPagesInOrder(float boost)
    {
        var numbers = Numbers(6, 60);
        ScoreDoc[] expected = [.. Fuse(numbers, 60, 5)
            .Select(hit => new ScoreDoc(hit.DocId, hit.Score * boost))
            .OrderByDescending(static hit => hit.Score).ThenBy(static hit => hit.DocId)];
        var query = Fusion(60, 5);
        query.Boost = boost;

        using var single = Search(numbers, 6);
        AssertPage(expected, expected.Length, single.Search(query, expected.Length));
        var found = new List<ScoreDoc>(single.Search(query, 4).ScoreDocs);
        while (found.Count < expected.Length)
        {
            var page = single.SearchAfter(found[^1], query, 4).ScoreDocs;
            Assert.NotEmpty(page);
            found.AddRange(page);
        }

        Assert.Equal(expected, found);
        AssertPage(expected, 20, SearchSeveral(numbers, 3).Search(query, 20));
    }

    [Fact(DisplayName = "Combined rankings: a document that is second in both lists comes before those that are first in one")]
    public void Fusion_SecondInBothLists_ComesFirst()
    {
        var first = new TopDocs(2, [new ScoreDoc(0, 9), new ScoreDoc(2, 8)]);
        var second = new TopDocs(2, [new ScoreDoc(1, 9), new ScoreDoc(2, 8)]);
        Assert.Equal(new ScoreDoc(2, 2f / 62), Assert.Single(RrfQuery.Combine([first, second], 1).ScoreDocs));

        (int First, int Second)[] numbers = [(9, 0), (0, 9), (8, 8)];
        using var searcher = Search(numbers, 1);
        Assert.Equal(new ScoreDoc(2, 2f / 62), Assert.Single(searcher.Search(Fusion(60, 1000), 1).ScoreDocs));
    }

    [Fact(DisplayName = "Combined rankings: a constant that cannot work is refused, and the largest one works")]
    public void Fusion_Constant_IsCheckedEverywhere()
    {
        var list = new TopDocs(1, [new ScoreDoc(3, 1)]);
        foreach (int k in new[] { -1, 0, int.MinValue })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => RrfQuery.Combine([list], 1, k));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RrfQuery(k));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => new RrfQuery(60, 0));
        Assert.Equal(1f / 2147483648f, Assert.Single(RrfQuery.Combine([list], 1, int.MaxValue).ScoreDocs).Score);
    }

    [Fact(DisplayName = "Combined rankings: a partial list makes the result partial")]
    public void Fusion_PartialList_MakesTheResultPartial()
    {
        var whole = new TopDocs(1, [new ScoreDoc(3, 1)]);
        Assert.False(RrfQuery.Combine([whole, whole], 1).IsPartial);
        Assert.True(RrfQuery.Combine([whole, whole.AsPartial()], 1).IsPartial);
    }

    [Fact(DisplayName = "Combined rankings: the window is part of a query's identity")]
    public void Fusion_Window_IsPartOfTheIdentity()
    {
        Assert.Equal(1000, new RrfQuery().WindowSize);
        Assert.Equal(new RrfQuery(60, 1000), new RrfQuery());
        Assert.NotEqual(new RrfQuery(60, 10), new RrfQuery(60, 11));
        Assert.NotEqual(
            QueryCache.CreateQueryFingerprint(new RrfQuery(60, 10)),
            QueryCache.CreateQueryFingerprint(new RrfQuery(60, 11)));
    }

    [Fact(DisplayName = "Combined rankings: vector ranks count over all indexes")]
    public void Fusion_VectorRanks_CountOverAllIndexes()
    {
        var reader = Track(new MultiReader([Index(0, Vector(0, 1)), Index(1, Vector(1, 0))]));
        var hits = reader.Search(new RrfQuery().Add(new VectorQuery("v", new float[] { 1, 0 }, 2)), 2).ScoreDocs;
        Assert.Equal([new ScoreDoc(1, 1f / 61), new ScoreDoc(0, 1f / 62)], hits);
    }

    #endregion

    #region Similar documents

    [Theory(DisplayName = "Similar documents: several indexes leave out only the document that was asked about")]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(5)]
    public void Similar_SeveralIndexes_LeaveOutOnlyTheSource(int source)
    {
        string[] bodies = ["orchard apple", "orchard pear", "orchard apple cider", "harbour", "orchard", "apple harbour"];
        var parts = bodies.Chunk(2).Select((chunk, i) => Index(i, [.. chunk.Select(Body)])).ToArray();
        var several = Track(new MultiReader(parts));
        var one = Track(new IndexSearcher(Index(9, [.. bodies.Select(Body)])));
        var query = new MoreLikeThisQuery(source, ["body"], new MoreLikeThisParameters { MinTermFreq = 1, MinDocFreq = 1 });

        var expected = one.Search(query, 6);
        Assert.NotEmpty(expected.ScoreDocs);
        foreach (var found in new[]
        {
            several.Search(query, 6), several.Search(query, 6, SortField.DocId), several.SearchWithFacets(query, 6, "kind").Results,
            several.Search(new RrfQuery().Add(query), 6),
        })
        {
            Assert.Equal(expected.TotalHits, found.TotalHits);
            Assert.Equal(expected.ScoreDocs.Select(static hit => hit.DocId).Order(), found.ScoreDocs.Select(static hit => hit.DocId).Order());
        }

        Assert.Equal(expected.TotalHits, several.SearchWithFacets(query, 1, "kind").Facets.Single().Buckets.Single().Count);
        Assert.Equal(1, several.Search(query, 1).ScoreDocs.Length);
    }

    #endregion

    #region The indexes, and the expected ranking

    private static RrfQuery Fusion(int k, int window) => new RrfQuery(k, window).Add(By("first")).Add(By("second"));

    /// <summary>Matches the documents with a positive number, and scores each with that number.</summary>
    private static FunctionScoreQuery By(string field) => new(new TermQuery("has", field), field, ScoreMode.Replace);

    private static (int First, int Second)[] Numbers(int seed, int count)
    {
        var random = new Random(seed); // NOSONAR: S2245, a repeatable test sequence.
        return [.. Enumerable.Range(0, count).Select(_ => (random.Next(30), random.Next(3) == 0 ? random.Next(30) : 0))];
    }

    private static ScoreDoc[] Fuse((int First, int Second)[] numbers, int k, int window)
    {
        var scores = new SortedDictionary<int, float>();
        foreach (Func<(int First, int Second), int> number in new Func<(int First, int Second), int>[] { static n => n.First, static n => n.Second })
        {
            int[] ranked = [.. Enumerable.Range(0, numbers.Length).Where(id => number(numbers[id]) > 0).OrderByDescending(id => number(numbers[id]))];
            for (int i = 0; i < ranked.Length; i++)
                scores[ranked[i]] = scores.GetValueOrDefault(ranked[i]) + (i < window ? 1f / (k + i + 1) : 0);
        }

        return [.. scores.Select(static pair => new ScoreDoc(pair.Key, pair.Value)).OrderByDescending(static hit => hit.Score)];
    }

    private static void AssertPage(ScoreDoc[] expected, int count, TopDocs found)
    {
        Assert.Equal(expected.Take(count), found.ScoreDocs);
        Assert.Equal(expected.Length, found.TotalHits);
        Assert.False(found.IsPartial);
    }

    private IndexSearcher Search((int First, int Second)[] numbers, int name) => new(Index(100 + name, [.. numbers.Select(Numbered)]));

    private MultiReader SearchSeveral((int First, int Second)[] numbers, int parts)
        => Track(new MultiReader([.. numbers.Chunk((numbers.Length + parts - 1) / parts)
            .Select((chunk, i) => Index(parts * 10 + i, [.. chunk.Select(Numbered)]))]));

    private static LeanDocument Numbered((int First, int Second) numbers)
    {
        var document = Body("numbered");
        foreach (var (field, number) in new[] { ("first", numbers.First), ("second", numbers.Second) })
        {
            if (number == 0)
                continue;
            document.Add(new StringField("has", field));
            document.Add(new NumericField(field, number));
        }

        return document;
    }

    private static LeanDocument Vector(params float[] values)
    {
        var document = Body("vector");
        document.Add(new VectorField("v", values));
        return document;
    }

    private static LeanDocument Body(string body)
    {
        var document = new LeanDocument();
        document.Add(new StringField("kind", "document"));
        document.Add(new TextField("body", body));
        return document;
    }

    /// <summary>Writes an index with three segments, or fewer when there are not enough documents.</summary>
    private MMapDirectory Index(int name, params LeanDocument[] documents)
    {
        string path = Path.Combine(_root, name.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(path);
        var directory = Track(new MMapDirectory(path));
        using var writer = new IndexWriter(directory, new IndexWriterConfig { StoreTermVectors = true, MergePolicy = NoMergePolicy.Instance, Schema = FieldUsageSchemas.SortAndFacet });
        foreach (var part in documents.Chunk((documents.Length + 2) / 3))
        {
            foreach (var document in part)
                writer.AddDocument(document);
            writer.Commit();
        }

        return directory;
    }

    private T Track<T>(T item) where T : IDisposable
    {
        _open.Add(item);
        return item;
    }

    #endregion
}
