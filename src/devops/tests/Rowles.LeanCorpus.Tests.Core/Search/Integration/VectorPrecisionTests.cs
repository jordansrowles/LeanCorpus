using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Scores that a float sum gets wrong, and settings that change between writers.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class VectorPrecisionTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const string Field = "v";

    [Theory(DisplayName = "Vector precision: Small parts count next to a large one")]
    [InlineData(4096, 1)]
    [InlineData(4096, 256)]
    public void SmallParts_CountNextToALargeOne(float large, int blocks)
    {
        // Sixteen is a multiple of the width of every vector register, so all the values are added in one lane.
        var whole = new float[65_552 * blocks / 256 + 16 * 1024];
        whole[0] = large;
        for (int i = 16; i < whole.Length; i += 16)
            whole[i] = 1;
        var part = new float[whole.Length];
        part[0] = large;

        double expected = large / Math.Sqrt(whole.Sum(static value => (double)value * value));
        Assert.Equal((float)expected, VectorQuery.CosineSimilarity(whole, part), 2e-6f);
        Assert.Equal((float)expected, VectorQuery.CosineSimilarity(part, whole), 2e-6f);
        Assert.Equal(1f, VectorQuery.CosineSimilarity(whole, whole), 1e-7f);
        Assert.True(VectorQuery.CosineSimilarity(whole, part) < VectorQuery.CosineSimilarity(whole, whole));
        double squared = whole.Sum(static value => (double)value * value);
        Assert.InRange(SimdVectorOps.SquaredNorm(whole) / squared, 1 - 1e-5, 1 + 1e-5);
        Assert.InRange(SimdVectorOps.DotProduct(whole, whole) / squared, 1 - 1e-5, 1 + 1e-5);
    }

    [Fact(DisplayName = "Vector precision: Every length and size gives the similarity that exact sums give")]
    public void EveryLengthAndSize_MatchesExactSums()
    {
        var random = new Random(41); // NOSONAR S2245: deterministic test data
        float[] sizes = [1, 1e-15f, 1e-25f, 1e-38f, 1e-42f, 1e15f, 1e25f, 3e38f];
        foreach (int length in Enumerable.Range(1, 70).Concat([768, 1_537]))
        {
            foreach (float first in sizes)
            {
                foreach (float second in sizes)
                {
                    float[] a = [.. Enumerable.Range(0, length).Select(_ => (float)(first * (random.NextDouble() * 2 - 1)))];
                    float[] b = [.. Enumerable.Range(0, length).Select(_ => (float)(second * (random.NextDouble() * 2 - 1)))];
                    Assert.Equal(Exact(a, b), VectorQuery.CosineSimilarity(a, b), 1e-6f);
                }
            }
        }

        Assert.Equal(0f, VectorQuery.CosineSimilarity([float.NaN, 1], [1, 1]));
        Assert.Equal(0f, VectorQuery.CosineSimilarity([1, 1], [float.PositiveInfinity, 1]));
    }

    [Fact(DisplayName = "Vector precision: Products too small for a float are not lost")]
    public void TinyProducts_AreNotLost()
    {
        // Each pair of values gives a product that a float rounds to zero.
        Assert.InRange(VectorQuery.CosineSimilarity([1, 1e-23f], [0, 1e-23f]), 0.99e-23f, 1.01e-23f);
        Assert.InRange(VectorQuery.CosineSimilarity([1, 1e-20f, 0], [0, 1e-28f, 1]), 0, 1.01e-45f);
        Assert.Equal(0f, VectorQuery.CosineSimilarity([1, 0], [0, 1]));
    }

    [Theory(DisplayName = "Vector precision: The graph and the exact search choose the same document by a tiny similarity")]
    [InlineData(true)]
    [InlineData(false)]
    public void TinySimilarity_DecidesTheNearest(bool graph)
    {
        using var directory = Directory($"tiny-{graph}");
        Write(directory, normalise: false, graph, [[0, 1, 0], [0, 1e-15f, 1e-32f]]);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(graph, Assert.Single(Assert.Single(searcher.GetSegmentReaders()).Info.VectorFields).HasGraph);

        var hit = Assert.Single(searcher.Search(new VectorQuery(Field, [1e12f, 0, 1e-5f], 1, efSearch: 2), 1).ScoreDocs);
        Assert.Equal(1, hit.DocId);
        Assert.InRange(hit.Score, 0.99e-34f, 1.01e-34f);
    }

    [Theory(DisplayName = "Vector precision: An index merges when NormaliseVectors was changed between writers")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ChangedNormalisation_Merges(bool first, bool graph)
    {
        using var directory = Directory($"changed-{first}-{graph}");
        float[][] older = [[3, 4], [0, 2]], newer = [[4, 3], [5, 0]];
        Write(directory, first, graph, older);
        Write(directory, !first, graph, newer);
        var query = new VectorQuery(Field, [2, 1], 4);
        (int Id, float Score)[] before = Results(directory, query);
        Assert.Equal(4, before.Length);

        using (var writer = new IndexWriter(directory, Config(normalise: true, graph)))
        {
            writer.ForceMerge(1);
            writer.Commit();
        }

        (int Id, float Score)[] after = Results(directory, query);
        Assert.Equal(before.Select(static hit => hit.Id), after.Select(static hit => hit.Id));
        Assert.All(before.Zip(after), static pair => Assert.Equal(pair.First.Score, pair.Second.Score, 1e-6f));

        using (var searcher = new IndexSearcher(directory))
        {
            var reader = Assert.Single(searcher.GetSegmentReaders());
            Assert.Equal(graph, Assert.Single(reader.Info.VectorFields).HasGraph);
            Assert.False(Assert.Single(reader.Info.VectorFields).Normalised);
            float[][] raw = first ? newer : older;
            Assert.All(raw, expected => Assert.Contains(Enumerable.Range(0, 4), id => reader.GetVector(Field, id)!.SequenceEqual(expected)));
        }

        // The merged index can be written to and merged again.
        Write(directory, normalise: true, graph, [[1, 1]]);
        using var last = new IndexWriter(directory, Config(normalise: true, graph));
        last.ForceMerge(1);
        last.Commit();
        Assert.Equal(5, Results(directory, new VectorQuery(Field, [2, 1], 5)).Length);
        Assert.True(IndexValidator.Check(directory).IsHealthy);
    }

    [Fact(DisplayName = "Vector precision: A filter does not take memory for each matching document")]
    public void Filter_DoesNotKeepScores()
    {
        const int Documents = 20_000;
        using var directory = Directory("filter");
        using (var writer = new IndexWriter(directory, Config(normalise: true, graph: false)))
        {
            for (int i = 0; i < Documents; i++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("all", "yes"));
                if (i == 12_345)
                    document.Add(new VectorField(Field, new float[] { 1, 1 }));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { ParallelSearch = false, EnableQueryCache = false });
        var query = new VectorQuery(Field, [1, 1], 1, filter: new MatchAllDocsQuery());
        Assert.Equal(12_345, Assert.Single(searcher.Search(query, 1).ScoreDocs).DocId);
        long before = GC.GetAllocatedBytesForCurrentThread();
        searcher.Search(query, 1);
        long used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(used < 8L * Documents, $"{used} bytes for {Documents} documents");
    }

    #region Helpers

    private static float Exact(float[] a, float[] b)
    {
        double dot = 0, first = 0, second = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            first += (double)a[i] * a[i];
            second += (double)b[i] * b[i];
        }

        return first == 0 || second == 0 ? 0 : (float)(dot / Math.Sqrt(first) / Math.Sqrt(second)); // NOSONAR: S1244, an exact zero has no direction.
    }

    private MMapDirectory Directory(string name)
    {
        string path = Path.Combine(fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        return new MMapDirectory(path);
    }

    private static IndexWriterConfig Config(bool normalise, bool graph) => new()
    {
        NormaliseVectors = normalise,
        BuildHnswOnFlush = graph,
        MergePolicy = NoMergePolicy.Instance,
    };

    private static void Write(MMapDirectory directory, bool normalise, bool graph, float[][] vectors)
    {
        using var writer = new IndexWriter(directory, Config(normalise, graph));
        foreach (float[] vector in vectors)
        {
            var document = new LeanDocument();
            document.Add(new VectorField(Field, vector));
            writer.AddDocument(document);
        }

        writer.Commit();
    }

    private static (int Id, float Score)[] Results(MMapDirectory directory, Query query)
    {
        using var searcher = new IndexSearcher(directory);
        return [.. searcher.Search(query, 10).ScoreDocs.Select(static hit => (hit.DocId, hit.Score))];
    }

    #endregion
}
