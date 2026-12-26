using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Compares vector searches with a check of every vector. The beam is as wide as the index, so a graph search has to give
/// the same documents as an exact one.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class VectorSearchReferenceTests : IDisposable
{
    private const int DocumentCount = 700;
    private readonly TestDirectoryFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Theory(DisplayName = "Vector searches: The nearest documents are the same as measuring every vector")]
    [InlineData(2, false, false)]
    [InlineData(3, true, true)]
    [InlineData(8, false, true)]
    [InlineData(19, true, false)]
    [InlineData(33, true, true)]
    public void Nearest_AreTheSameDocuments(int dimension, bool normalise, bool graph)
    {
        var random = new Random(dimension); // NOSONAR: S2245, repeatable test data, not security.
        using var directory = new MMapDirectory(_fixture.Path);
        var books = Build(directory, random, dimension, normalise, graph);
        using var searcher = new IndexSearcher(directory);

        for (int round = 0; round < 400; round++)
        {
            string field = random.Next(4) == 0 ? "loud" : "vector";
            float boost = random.Next(6) switch { 0 => 2.5f, 1 => -1f, 2 => 0f, _ => 1f };
            float[] vector = random.Next(10) == 0 ? new float[dimension] : Vector(random, dimension);
            int share = random.Next(2) == 0 ? 1 : new[] { 2, 10, 50, 1_000 }[random.Next(4)];
            int topK = new[] { 1, 5, 40, 2_000 }[random.Next(4)];
            Query? filter = share == 1 ? null : new TermQuery("share", $"{share}");
            var query = new VectorQuery(field, vector, topK, efSearch: DocumentCount, oversamplingFactor: random.Next(-1, 4), filter) { Boost = boost };
            string name = $"round {round}: {field}, top {topK}, every {share}, boost {boost}";

            bool directed = vector.Any(value => value != 0f);
            ScoreDoc[] expected = !directed ? [] :
            [
                .. books.Where(book => !book.Deleted && book.Vector is not null && book.Id % share == 0)
                    .Select(book => new ScoreDoc(book.Id, Score(book, vector, boost, field)))
                    .OrderByDescending(hit => hit.Score).ThenBy(hit => hit.DocId).Take(topK),
            ];

            // Asking for fewer results does not change which documents are chosen.
            int count = random.Next(3) == 0 ? random.Next(1, 12) : books.Length;
            Check(name, expected, searcher.Search(query, count), count);

            // In a larger query the chosen documents stay the same, whatever else that query asks for.
            var both = new BooleanQuery.Builder().Add(query, Occur.Must).Add(new ConstantScoreQuery(new TermQuery("share", "2"), 0f), Occur.Must).Build();
            Check(name + ", with a clause", [.. expected.Where(hit => hit.DocId % 2 == 0)], searcher.Search(both, count), count);

            // Ranks tell apart scores that are too close for Check, so the vector ranking checked above is the one to fuse.
            var ranked = searcher.Search(query, books.Length);
            Check(name + ", all", expected, ranked, books.Length);
            var other = searcher.Search(new TermQuery("share", "10"), books.Length);
            var fused = new RrfQuery(7).Add(query).Add(new TermQuery("share", "10"));
            Check(name + ", fused", Fuse(7, ranked.ScoreDocs, other.ScoreDocs), searcher.Search(fused, count), count);

            if (expected.Length > 0)
            {
                var hit = expected[random.Next(expected.Length)];
                Assert.Equal(hit.Score, searcher.Explain(query, hit.DocId)!.Score, 1e-5f);
                var outside = books.FirstOrDefault(book => !book.Deleted && book.Vector is not null && expected.All(chosen => chosen.DocId != book.Id));
                if (outside is not null)
                    Assert.Equal(0f, searcher.Explain(query, outside.Id)!.Score);
            }
        }
    }

    #region Helpers

    /// <summary>Scores are compared with a small tolerance, and documents whose scores are within it may be in either order.</summary>
    private static void Check(string name, ScoreDoc[] expected, TopDocs actual, int count)
    {
        Assert.True(expected.Length == actual.TotalHits, $"{name}: expected {expected.Length} hits, found {actual.TotalHits}");
        Assert.Equal(Math.Min(count, expected.Length), actual.ScoreDocs.Length);
        for (int i = 0; i < actual.ScoreDocs.Length; i++)
        {
            Assert.True(MathF.Abs(expected[i].Score - actual.ScoreDocs[i].Score) <= 2e-5f,
                $"{name}: place {i} expected {expected[i]}, found {actual.ScoreDocs[i]}");
        }
    }

    private static ScoreDoc[] Fuse(int k, params ScoreDoc[][] lists)
        => [.. lists.SelectMany(list => list.Select((hit, rank) => (hit.DocId, Share: 1f / (k + rank + 1))))
            .GroupBy(entry => entry.DocId).Select(group => new ScoreDoc(group.Key, group.Sum(entry => entry.Share)))
            .OrderByDescending(hit => hit.Score).ThenBy(hit => hit.DocId)];

    private static float Score(Book book, float[] query, float boost, string field)
    {
        double dot = 0, first = 0, second = 0;
        for (int i = 0; i < query.Length; i++)
        {
            dot += (double)query[i] * book.Vector![i];
            first += (double)query[i] * query[i];
            second += (double)book.Vector[i] * book.Vector[i];
        }

        double cosine = second == 0 ? 0 : dot / Math.Sqrt(first * second);
        return (float)(cosine * boost * (field == "loud" ? book.Loudness : 1));
    }

    private static float[] Vector(Random random, int dimension)
        => [.. Enumerable.Range(0, dimension).Select(_ => (float)(random.NextDouble() * 2 - 1))];

    private static Book[] Build(MMapDirectory directory, Random random, int dimension, bool normalise, bool graph)
    {
        Book[] books = [.. Enumerable.Range(0, DocumentCount).Select(i => new Book(i, i % 13 == 5, i % 9 == 4 ? null : Vector(random, dimension), 0.5f + i % 4))];
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            NormaliseVectors = normalise,
            BuildHnswOnFlush = graph,
            HnswBuildConfig = new HnswBuildConfig { M = 8, EfConstruction = 60 },
            HnswSeed = 1,
        });
        foreach (var book in books)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", $"{book.Id}"));
            foreach (int share in new[] { 2, 10, 50, 1_000 }.Where(share => book.Id % share == 0))
                document.Add(new StringField("share", $"{share}"));
            if (book.Vector is { } vector)
            {
                document.Add(new VectorField("vector", vector));
                document.Add(new VectorField("loud", vector, book.Loudness));
            }

            writer.AddDocument(document);
            if (book.Id is 399 or 649)
                writer.Commit();
        }

        foreach (var book in books.Where(book => book.Deleted))
            writer.DeleteDocuments(new TermQuery("id", $"{book.Id}"));
        writer.Commit();
        return books;
    }

    private sealed record Book(int Id, bool Deleted, float[]? Vector, float Loudness);

    #endregion
}
