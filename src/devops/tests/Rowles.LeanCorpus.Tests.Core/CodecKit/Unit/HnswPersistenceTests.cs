using System.Buffers;
using System.IO;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Contains unit tests for HNSW Persistence.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class HnswPersistenceTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public HnswPersistenceTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class ArrayVectorSource : IVectorSource
    {
        private readonly float[][] _vectors;
        public ArrayVectorSource(float[][] vectors)
        {
            _vectors = vectors;
            Dimension = vectors.Length > 0 ? vectors[0].Length : 0;
        }

        public int Dimension { get; }
        public int Count => _vectors.Length;
        public ReadOnlySpan<float> GetVector(int docId) => _vectors[docId];
        public bool HasVector(int docId) => docId >= 0 && docId < _vectors.Length;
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

    /// <summary>
    /// Verifies the Roundtrip: Preserves Adjacency scenario.
    /// </summary>
    [Fact(DisplayName = "Roundtrip: Preserves Adjacency")]
    public void Roundtrip_PreservesAdjacency()
    {
        var vectors = BuildRandomVectors(count: 100, dim: 16, seed: 1234);
        var source = new ArrayVectorSource(vectors);
        var config = new HnswBuildConfig { M = 8, M0 = 16, EfConstruction = 50 };

        var built = HnswGraphBuilder.Build(source, Enumerable.Range(0, vectors.Length).ToArray(), config, seed: 42L);
        built.Freeze();

        var path = Path.Combine(_fixture.Path, "hnsw_roundtrip.hnsw");
        HnswWriter.Write(path, built, source.Dimension, normalised: false);

        using (var input = new Rowles.LeanCorpus.Store.IndexInput(path))
        using (var frame = CodecFileReader.Open(input, CodecCatalog.Default.GetFile("leancorpus.vectors.hnsw")))
        {
            Assert.Equal(CodecFileWriter.CurrentFrameVersion, frame.Metadata.FrameVersion);
            Assert.Equal(CodecConstants.HnswVersion, frame.Metadata.FormatVersion);
            frame.ValidateChecksum();
        }

        using var loaded = HnswReader.Read(path, source);

        Assert.Equal(built.NodeCount, loaded.NodeCount);
        Assert.Equal(built.MaxLevel, loaded.MaxLevel);
        Assert.Equal(built.EntryPoint, loaded.EntryPoint);
        Assert.Equal(built.Seed, loaded.Seed);
        Assert.Equal(built.M, loaded.M);
        Assert.Equal(built.M0, loaded.M0);
        Assert.Equal(built.EfConstruction, loaded.EfConstruction);

        for (int level = 0; level <= built.MaxLevel; level++)
        {
            var originalNodes = built.GetNodesAtLevel(level).OrderBy(x => x).ToArray();
            var loadedNodes = loaded.GetNodesAtLevel(level).OrderBy(x => x).ToArray();
            Assert.Equal(originalNodes, loadedNodes);

            foreach (var docId in originalNodes)
            {
                var origNeighbours = built.GetNeighbours(docId, level).ToArray().OrderBy(x => x).ToArray();
                var loadedNeighbours = loaded.GetNeighbours(docId, level).ToArray().OrderBy(x => x).ToArray();
                Assert.Equal(origNeighbours, loadedNeighbours);
            }
        }
    }

    [Theory]
    [InlineData(0, -1, 0)]
    [InlineData(1, -1, 0)]
    [InlineData(0, -2, 0)]
    public void Read_InvalidNegativeLevel_ReportsTheLevel(int nodeCount, int maxLevel, int levelCount)
    {
        string path = Path.Combine(_fixture.Path, $"negative-{nodeCount}-{maxLevel}.hnsw");
        WriteSyntheticHnswFile(path, nodeCount, maxLevel, levelCount);
        var source = new TrivialVectorSource { Dimension = 16 };

        var error = Assert.Throws<InvalidDataException>(() => HnswReader.Read(path, source));

        Assert.Equal($"HNSW file at '{path}' has negative maxLevel ({maxLevel}).", error.Message);
    }

    [Fact(DisplayName = "Normal read defers canonical checksum validation")]
    public void Read_DefersCanonicalChecksumValidation()
    {
        var vectors = BuildRandomVectors(count: 8, dim: 4, seed: 17);
        var source = new ArrayVectorSource(vectors);
        var graph = HnswGraphBuilder.Build(
            source,
            Enumerable.Range(0, vectors.Length).ToArray(),
            new HnswBuildConfig { M = 4, M0 = 8, EfConstruction = 20 },
            seed: 19L);
        graph.Freeze();
        string path = Path.Combine(_fixture.Path, "hnsw_corrupt_checksum.hnsw");
        HnswWriter.Write(path, graph, source.Dimension, normalised: false);
        byte[] bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 0x01;
        File.WriteAllBytes(path, bytes);

        using var loaded = HnswReader.Read(path, source);
        Assert.Equal(graph.NodeCount, loaded.NodeCount);

        using var input = new Rowles.LeanCorpus.Store.IndexInput(path);
        using var frame = CodecFileReader.Open(input, CodecCatalog.Default.GetFile("leancorpus.vectors.hnsw"));
        var exception = Assert.Throws<CodecFileException>(frame.ValidateChecksum);
        Assert.Equal(CodecFileErrorCode.ChecksumMismatch, exception.ErrorCode);
    }

    /// <summary>
    /// Verifies the Roundtrip: Search Results Identical scenario.
    /// </summary>
    [Fact(DisplayName = "Roundtrip: Search Results Identical")]
    public void Roundtrip_SearchResultsIdentical()
    {
        var vectors = BuildRandomVectors(count: 200, dim: 32, seed: 7);
        var source = new ArrayVectorSource(vectors);
        var config = new HnswBuildConfig { M = 8, M0 = 16, EfConstruction = 60 };

        var built = HnswGraphBuilder.Build(source, Enumerable.Range(0, vectors.Length).ToArray(), config, seed: 99L);
        built.Freeze();

        var path = Path.Combine(_fixture.Path, "hnsw_search.hnsw");
        HnswWriter.Write(path, built, source.Dimension, normalised: false);
        using var loaded = HnswReader.Read(path, source);

        var options = new HnswTraversalOptions { Ef = 50, TopK = 10 };
        foreach (float[] query in vectors)
        {
            Assert.Equal(
                built.Search(query, options).Select(static hit => (hit.DocId, hit.Score)),
                loaded.Search(query, options).Select(static hit => (hit.DocId, hit.Score)));
        }
    }

    [Fact(DisplayName = "Remap: Empty Top Levels Are Removed Before Rewrite")]
    public void Remap_RemovesEmptyTopLevelsBeforeRewrite()
    {
        var sourcePath = Path.Combine(_fixture.Path, "hnsw_remap_source.hnsw");
        WriteSyntheticHnswFile(sourcePath, nodeCount: 2, maxLevel: 1, levelCount: 2, writeLevelData: bw =>
        {
            bw.Write(1); // level 1
            bw.Write(1); // docId
            bw.Write(0); // neighbours

            bw.Write(2); // level 0
            bw.Write(0); // docId
            bw.Write(0); // neighbours
            bw.Write(1); // docId
            bw.Write(0); // neighbours
        });

        var source = new TrivialVectorSource { Dimension = 16 };
        using var remapped = HnswReader.Read(
            sourcePath, source, expectedNormalised: false,
            docIdRemap: new Dictionary<int, int> { [0] = 0 });

        Assert.Equal(0, remapped.MaxLevel);
        Assert.Equal(1, remapped.LevelCount);
        Assert.Equal(1, remapped.NodeCount);

        var rewrittenPath = Path.Combine(_fixture.Path, "hnsw_remap_rewritten.hnsw");
        HnswWriter.Write(rewrittenPath, remapped, source.Dimension, normalised: false);

        using var rewritten = HnswReader.Read(rewrittenPath, source);
        Assert.Equal(0, rewritten.MaxLevel);
        Assert.Equal(1, rewritten.LevelCount);
        Assert.Equal(1, rewritten.NodeCount);
    }

    /// <summary>
    /// Writes a synthetic HNSW file with controlled header values.
    /// Body format: dimension(4) normalised(1) m(4) m0(4) efConstruction(4) seed(8)
    ///              entryPoint(4) maxLevel(4) nodeCount(4) levelCount(4) [levelData...]
    /// </summary>
    private static void WriteSyntheticHnswFile(string filePath,
        int nodeCount, int maxLevel, int levelCount, int dimension = 16,
        Action<BinaryWriter>? writeLevelData = null)
    {
        using var bodyStream = new MemoryStream();
        using (var bw = new BinaryWriter(bodyStream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(dimension);
            bw.Write((byte)0); // normalised
            bw.Write(8);       // m
            bw.Write(16);      // m0
            bw.Write(50);      // efConstruction
            bw.Write(42L);     // seed
            bw.Write(0);       // entryPoint
            bw.Write(maxLevel);
            bw.Write(nodeCount);
            bw.Write(levelCount);
            writeLevelData?.Invoke(bw);
        }
        bodyStream.Position = 0;
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var fileWriter = new BinaryWriter(fs, System.Text.Encoding.UTF8, leaveOpen: false);
        CodecFileHeader.Write(fileWriter, CodecFormats.Hnsw,
            new ReadOnlySpan<byte>(bodyStream.GetBuffer(), 0, (int)bodyStream.Length));
    }

    private sealed class TrivialVectorSource : IVectorSource
    {
        public int Dimension { get; init; }
        public int Count => 10;
        public ReadOnlySpan<float> GetVector(int docId) => throw new NotSupportedException();
        public bool HasVector(int docId) => (uint)docId < (uint)Count;
    }

    [Fact(DisplayName = "Malformed File: Negative nodeCount throws")]
    public void Read_ThrowsOnNegativeNodeCount()
    {
        var path = Path.Combine(_fixture.Path, "malformed_neg_nodecount.hnsw");
        WriteSyntheticHnswFile(path, nodeCount: -1, maxLevel: 0, levelCount: 1);
        var source = new TrivialVectorSource { Dimension = 16 };
        var ex = Assert.Throws<InvalidDataException>(() => HnswReader.Read(path, source));
        Assert.Contains("nodeCount", ex.Message);
    }

    [Theory(DisplayName = "Malformed File: A level count that does not fit the highest level throws")]
    [InlineData(10, 0, -1)]
    [InlineData(0, 0, -1)]
    [InlineData(10, 2, 5)]
    [InlineData(10, 2, 2)]
    [InlineData(0, 2, 5)]
    public void Read_ThrowsOnInvalidLevelCount(int nodeCount, int maxLevel, int levelCount)
    {
        var path = Path.Combine(_fixture.Path, $"malformed_levelcount_{nodeCount}_{maxLevel}_{levelCount}.hnsw");
        WriteSyntheticHnswFile(path, nodeCount, maxLevel, levelCount);
        var source = new TrivialVectorSource { Dimension = 16 };
        var ex = Assert.Throws<InvalidDataException>(() => HnswReader.Read(path, source));
        Assert.Contains($"levelCount {levelCount}", ex.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Malformed File: Non-empty graph missing declared upper layers throws")]
    public void Read_ThrowsWhenNonEmptyGraphHasTooFewLevels()
    {
        var path = Path.Combine(_fixture.Path, "malformed_levelcount_lt_maxlevel.hnsw");
        WriteSyntheticHnswFile(path, nodeCount: 1, maxLevel: 1, levelCount: 1, writeLevelData: bw =>
        {
            bw.Write(1); // level 0 node count
            bw.Write(0); // docId
            bw.Write(0); // neighbour count
        });
        var source = new TrivialVectorSource { Dimension = 16 };
        var ex = Assert.Throws<InvalidDataException>(() => HnswReader.Read(path, source));
        Assert.Contains("levelCount", ex.Message);
    }

    [Fact(DisplayName = "Malformed File: Negative nodes per level throws")]
    public void Read_ThrowsOnNegativeNodesPerLevel()
    {
        var path = Path.Combine(_fixture.Path, "malformed_neg_nodes.hnsw");
        WriteSyntheticHnswFile(path, nodeCount: 10, maxLevel: 0, levelCount: 1, writeLevelData: bw =>
        {
            bw.Write(-1); // negative nodes count for level 0
        });
        var source = new TrivialVectorSource { Dimension = 16 };
        var ex = Assert.Throws<InvalidDataException>(() => HnswReader.Read(path, source));
        Assert.Contains("nodes", ex.Message);
    }

    [Fact(DisplayName = "Malformed File: Negative neighCount throws")]
    public void Read_ThrowsOnNegativeNeighCount()
    {
        var path = Path.Combine(_fixture.Path, "malformed_neg_neighcount.hnsw");
        WriteSyntheticHnswFile(path, nodeCount: 10, maxLevel: 0, levelCount: 1, writeLevelData: bw =>
        {
            bw.Write(1);  // one node at level 0
            bw.Write(0);  // docId
            bw.Write(-1); // negative neighCount
        });
        var source = new TrivialVectorSource { Dimension = 16 };
        var ex = Assert.Throws<InvalidDataException>(() => HnswReader.Read(path, source));
        Assert.Contains("neighCount", ex.Message);
    }

    [Fact(DisplayName = "Malformed File: neighCount exceeds nodeCount throws")]
    public void Read_ThrowsOnNeighCountExceedsNodeCount()
    {
        var path = Path.Combine(_fixture.Path, "malformed_neighcount_gt_nodecount.hnsw");
        WriteSyntheticHnswFile(path, nodeCount: 5, maxLevel: 0, levelCount: 1, writeLevelData: bw =>
        {
            bw.Write(1); // one node at level 0
            bw.Write(0); // docId
            bw.Write(50); // neighCount > nodeCount (5)
        });
        var source = new TrivialVectorSource { Dimension = 16 };
        var ex = Assert.Throws<InvalidDataException>(() => HnswReader.Read(path, source));
        Assert.Contains("neighCount", ex.Message);
    }
}
