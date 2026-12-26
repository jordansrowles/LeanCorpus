using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Contains unit tests for HNSW End-to-end.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class HnswEndToEndTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public HnswEndToEndTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static float[][] BuildRandomVectors(int count, int dim, int seed)
    {
        var rnd = new Random(seed);
        var vectors = new float[count][];
        for (int i = 0; i < count; i++)
        {
            var v = new float[dim];
            for (int d = 0; d < dim; d++)
                v[d] = (float)(rnd.NextDouble() * 2 - 1);
            vectors[i] = v;
        }
        return vectors;
    }

    [Fact(DisplayName = "Exact vector search returns requested top K independent of efSearch")]
    public void Search_ReturnsRequestedTopK_WhenEfSearchIsSmaller()
    {
        const int documentCount = 128;
        const int dimension = 16;
        const int topK = 100;
        var vectors = BuildRandomVectors(documentCount, dimension, seed: 20261029);
        var directory = new MMapDirectory(SubDir("hnsw_ef_below_top_k"));
        var config = new IndexWriterConfig
        {
            BuildHnswOnFlush = false,
            NormaliseVectors = true,
            HnswBuildConfig = new HnswBuildConfig { M = 16, M0 = 32, EfConstruction = 100 },
            HnswSeed = 1L,
        };

        using (var writer = new IndexWriter(directory, config))
        {
            for (int i = 0; i < vectors.Length; i++)
            {
                var document = new LeanDocument();
                document.Add(new VectorField("embedding", new ReadOnlyMemory<float>(vectors[i])));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var results = searcher.Search(
            new VectorQuery("embedding", vectors[0], topK: topK, efSearch: 64),
            topK,
            TestContext.Current.CancellationToken);

        Assert.Equal(topK, results.ScoreDocs.Length);

        // The query's own number counts, whatever the caller asks for.
        var fewer = searcher.Search(new VectorQuery("embedding", vectors[0], topK: 7, efSearch: 64), topK, TestContext.Current.CancellationToken);
        Assert.Equal(results.ScoreDocs.Take(7), fewer.ScoreDocs);
    }

    [Fact(DisplayName = "Exact vector search handles large top K and oversampling")]
    public void Search_LargeTopKAndOversampling_FindEveryVector()
    {
        const int documentCount = 128;
        const int dimension = 16;
        var vectors = BuildRandomVectors(documentCount, dimension, seed: 20261030);
        var directory = new MMapDirectory(SubDir("hnsw_large_oversampling"));
        var config = new IndexWriterConfig
        {
            BuildHnswOnFlush = false,
            NormaliseVectors = true,
            HnswBuildConfig = new HnswBuildConfig { M = 16, M0 = 32, EfConstruction = 100 },
            HnswSeed = 1L,
        };

        using (var writer = new IndexWriter(directory, config))
        {
            foreach (float[] vector in vectors)
            {
                var document = new LeanDocument();
                document.Add(new VectorField("embedding", new ReadOnlyMemory<float>(vector)));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var results = searcher.Search(
            new VectorQuery(
                "embedding",
                vectors[0],
                topK: int.MaxValue / 2 + 1,
                efSearch: 1,
                oversamplingFactor: 2),
            documentCount,
            TestContext.Current.CancellationToken);

        Assert.Equal(documentCount, results.ScoreDocs.Length);
        Assert.Equal(documentCount, results.TotalHits);
    }

    [Fact(DisplayName = "Exact vector search skips a deleted nearest vector and refills top K")]
    public void Search_DeletedNearestVector_IsSkippedAndTopKIsRefilled()
    {
        var directory = new MMapDirectory(SubDir("hnsw_deleted_nearest_vector"));
        var config = new IndexWriterConfig
        {
            BuildHnswOnFlush = false,
            NormaliseVectors = true,
            HnswBuildConfig = new HnswBuildConfig { M = 4, M0 = 8, EfConstruction = 16 },
            HnswSeed = 7L,
        };
        float[][] vectors =
        [
            [1f, 0f],
            [0.9f, 0.1f],
            [0.8f, 0.2f],
            [0f, 1f],
        ];

        using (var writer = new IndexWriter(directory, config))
        {
            for (int i = 0; i < vectors.Length; i++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", $"doc-{i}"));
                document.Add(new VectorField("embedding", new ReadOnlyMemory<float>(vectors[i])));
                writer.AddDocument(document);
            }
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("id", "doc-0"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.False(Assert.Single(searcher.GetSegmentReaders()).IsLive(0));
        var results = searcher.Search(
            new VectorQuery("embedding", vectors[0], topK: 1, efSearch: 1),
            1,
            TestContext.Current.CancellationToken);

        Assert.Single(results.ScoreDocs);
        Assert.Equal(1, results.ScoreDocs[0].DocId);
    }

    [Fact(DisplayName = "Exact vector search matches the flat cosine oracle")]
    public void ExactVectorSearch_MatchesFlatBaseline()
    {
        var dir = new MMapDirectory(SubDir("hnsw_e2e_recall"));
        var config = new IndexWriterConfig
        {
            BuildHnswOnFlush = false,
            NormaliseVectors = true,
        };

        const int n = 300;
        const int dim = 32;
        var vectors = BuildRandomVectors(n, dim, seed: 11);

        using (var writer = new IndexWriter(dir, config))
        {
            for (int i = 0; i < n; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new VectorField("embedding", new ReadOnlyMemory<float>(vectors[i])));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        var query = BuildRandomVectors(1, dim, seed: 99)[0];
        const int topK = 10;
        var truth = Enumerable.Range(0, n)
            .Select(i => (DocId: i, Score: Cosine(query, vectors[i])))
            .OrderByDescending(static t => t.Score)
            .Take(topK)
            .ToArray();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new VectorQuery("embedding", query, topK: topK, efSearch: 100), topK, TestContext.Current.CancellationToken);

        Assert.Equal(truth.Select(static t => t.DocId), results.ScoreDocs.Select(static hit => hit.DocId));
        for (int i = 0; i < topK; i++)
            Assert.Equal(truth[i].Score, results.ScoreDocs[i].Score, 5);

        // Written out in full rather than shared with the product.
        static double Cosine(float[] a, float[] b)
        {
            double dot = 0, lengthA = 0, lengthB = 0;
            for (int i = 0; i < a.Length; i++)
            {
                dot += (double)a[i] * b[i];
                lengthA += (double)a[i] * a[i];
                lengthB += (double)b[i] * b[i];
            }

            return dot / Math.Sqrt(lengthA * lengthB);
        }
    }

    /// <summary>
    /// Verifies the Multiple Vector Fields: Per Doc Queried Independently scenario.
    /// </summary>
    [Fact(DisplayName = "Multiple Vector Fields: Per Doc Queried Independently")]
    public void MultipleVectorFields_PerDoc_QueriedIndependently()
    {
        var dir = new MMapDirectory(SubDir("hnsw_multi_field"));
        var cfg = new IndexWriterConfig
        {
            BuildHnswOnFlush = false,
            NormaliseVectors = true,
            HnswBuildConfig = new HnswBuildConfig { M = 8, M0 = 16, EfConstruction = 50 },
            HnswSeed = 7L,
        };

        // Field A: doc 0 = X axis, doc 1 = Y axis
        // Field B: doc 0 = Y axis, doc 1 = X axis
        using (var writer = new IndexWriter(dir, cfg))
        {
            var d0 = new LeanDocument();
            d0.Add(new VectorField("vecA", new ReadOnlyMemory<float>([1f, 0f, 0f, 0f])));
            d0.Add(new VectorField("vecB", new ReadOnlyMemory<float>([0f, 1f, 0f, 0f])));
            writer.AddDocument(d0);

            var d1 = new LeanDocument();
            d1.Add(new VectorField("vecA", new ReadOnlyMemory<float>([0f, 1f, 0f, 0f])));
            d1.Add(new VectorField("vecB", new ReadOnlyMemory<float>([1f, 0f, 0f, 0f])));
            writer.AddDocument(d1);

            writer.Commit();
        }

        using var searcher = new IndexSearcher(dir);

        var resA = searcher.Search(new VectorQuery("vecA", [1f, 0f, 0f, 0f], topK: 1), 1, TestContext.Current.CancellationToken);
        // TopK bounds the selected set, so TotalHits is its size (issue #121, ADR049).
        Assert.Equal(1, resA.TotalHits);
        Assert.Equal(0, resA.ScoreDocs[0].DocId);

        var resB = searcher.Search(new VectorQuery("vecB", [1f, 0f, 0f, 0f], topK: 1), 1, TestContext.Current.CancellationToken);
        Assert.Equal(1, resB.TotalHits);
        Assert.Equal(1, resB.ScoreDocs[0].DocId);
    }

    /// <summary>
    /// Verifies the HNSW Disabled: Falls Back To Flat Scan scenario.
    /// </summary>
    [Fact(DisplayName = "Vector search without a graph ranks every vector exactly")]
    public void VectorSearch_UsesExactScan()
    {
        var dir = new MMapDirectory(SubDir("hnsw_disabled"));
        var cfg = new IndexWriterConfig { BuildHnswOnFlush = false };

        using (var writer = new IndexWriter(dir, cfg))
        {
            // doc 0 = pure X, doc 1 = mostly X, doc 2 = Y, doc 3 = Z, doc 4 = -X
            float[][] vecs =
            [
                [1f, 0f, 0f],
                [0.9f, 0.1f, 0f],
                [0f, 1f, 0f],
                [0f, 0f, 1f],
                [-1f, 0f, 0f],
            ];
            for (int i = 0; i < vecs.Length; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new VectorField("v", new ReadOnlyMemory<float>(vecs[i])));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new VectorQuery("v", [1f, 0f, 0f], topK: 2), 2, TestContext.Current.CancellationToken);
        // Doc 0 (exact) should be top, doc 1 (close) second.
        Assert.Equal([0, 1], results.ScoreDocs.Select(static hit => hit.DocId));

        var all = searcher.Search(new VectorQuery("v", [1f, 0f, 0f], topK: 5), 5, TestContext.Current.CancellationToken);
        Assert.Equal([0, 1, 2, 3, 4], all.ScoreDocs.Select(static hit => hit.DocId));
        Assert.Equal(all.ScoreDocs[2].Score, all.ScoreDocs[3].Score);
        Assert.True(all.ScoreDocs[3].Score > all.ScoreDocs[4].Score);
    }

    [Fact(DisplayName = "Vector Search: Very Small Non-Zero Query Is Normalised and Finds The Closest Document")]
    public void VectorSearch_NormalisesVerySmallNonZeroQuery()
    {
        var dir = new MMapDirectory(SubDir("hnsw_small_nonzero_vector"));
        var config = new IndexWriterConfig
        {
            BuildHnswOnFlush = false,
            NormaliseVectors = true,
        };

        using (var writer = new IndexWriter(dir, config))
        {
            var closest = new LeanDocument();
            closest.Add(new VectorField("embedding", new float[] { 1e-23f, 1e-23f }));
            writer.AddDocument(closest);

            var other = new LeanDocument();
            other.Add(new VectorField("embedding", new float[] { 1e-23f, 0f }));
            writer.AddDocument(other);

            var zero = new LeanDocument();
            zero.Add(new VectorField("embedding", new float[] { 0f, 0f }));
            writer.AddDocument(zero);

            writer.Commit();
        }

        using var searcher = new IndexSearcher(dir);
        var stored = Assert.IsType<float[]>(searcher.GetSegmentReaders()[0].GetVector("embedding", 0));
        Assert.Equal(1f / MathF.Sqrt(2f), stored[0], 6);
        Assert.Equal(1f / MathF.Sqrt(2f), stored[1], 6);
        var storedZero = Assert.IsType<float[]>(searcher.GetSegmentReaders()[0].GetVector("embedding", 2));
        Assert.All(storedZero, static value => Assert.Equal(0f, value));

        var results = searcher.Search(
            new VectorQuery("embedding", new float[] { 1e-23f, 1e-23f }, topK: 1),
            1,
            TestContext.Current.CancellationToken);

        // TopK bounds the selected set, so TotalHits is its size (issue #121, ADR049).
        Assert.Equal(1, results.TotalHits);
        Assert.Single(results.ScoreDocs);
        Assert.Equal(0, results.ScoreDocs[0].DocId);
        Assert.Equal(1f, results.ScoreDocs[0].Score, 5);
    }
}
