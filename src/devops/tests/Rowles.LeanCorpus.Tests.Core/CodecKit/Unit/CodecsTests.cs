using System.Text;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Contains unit tests for Codecs.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class CodecsTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public CodecsTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact(DisplayName = "Dic File: Round-trip All Terms Recoverable")]
    public void DicFile_RoundTrip_AllTermsRecoverable()
    {
        var filePath = System.IO.Path.Combine(_fixture.Path, "roundtrip");
        var terms = Enumerable.Range(0, 1000)
            .Select(i => $"term_{i:D5}")
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        var postingsOffsets = new Dictionary<string, long>();
        long offset = 0;
        foreach (var term in terms)
        {
            postingsOffsets[term] = offset;
            offset += 100;
        }

        TermDictionaryWriter.Write(filePath + ".dic", terms, postingsOffsets);
        using var reader = TermDictionaryReader.Open(filePath + ".dic");

        foreach (var term in terms)
        {
            Assert.True(reader.TryGetPostingsOffset(term, out long readOffset));
            Assert.Equal(postingsOffsets[term], readOffset);
        }
    }

    [Fact(DisplayName = "Nrm File: Round-trip Quantised Values Restored")]
    public void NrmFile_RoundTrip_QuantisedValuesRestored()
    {
        var filePath = System.IO.Path.Combine(_fixture.Path, "nrmfile");
        var norms = new float[100];
        for (int i = 0; i < norms.Length; i++)
            norms[i] = 1.0f / (1.0f + i);

        // Write as per-field format.
        var fieldNorms = new Dictionary<string, float[]>(StringComparer.Ordinal)
        {
            ["testfield"] = norms
        };
        NormsWriter.Write(filePath + ".nrm", fieldNorms);
        var restored = NormsReader.Read(filePath + ".nrm");

        Assert.True(restored.Norms.ContainsKey("testfield"));
        var restoredNorms = restored.Norms["testfield"];
        Assert.Equal(norms.Length, restoredNorms.Length);
        for (int i = 0; i < norms.Length; i++)
        {
            float restoredFloat = restoredNorms[i] / 255f;
            Assert.InRange(restoredFloat, norms[i] - 0.01f, norms[i] + 0.01f);
        }

        Assert.False(restored.Boosts.ContainsKey("testfield"));
    }

    [Fact(DisplayName = "Fdt File: Stored Fields Exact Retrieval By Doc ID")]
    public void FdtFile_StoredFields_ExactRetrievalByDocId()
    {
        var filePath = System.IO.Path.Combine(_fixture.Path, "fdtfile");
        // Three blocks, the last of them not full.
        var docs = Enumerable.Range(0, 40).Select(static i => new Dictionary<string, List<string>> { ["title"] = [$"Document {i}"] }).ToArray();

        StoredFieldsWriter.Write(filePath + ".fdt", filePath + ".fdx", docs, blockSize: 16);
        using var reader = StoredFieldsReader.Open(filePath + ".fdt", filePath + ".fdx");

        for (int i = 0; i < docs.Length; i++)
        {
            var stored = reader.ReadDocument(i);
            Assert.Equal(docs[i], stored);
        }
    }

    [Fact(DisplayName = "Del File: Serialise Deserialise Bitset Preserved")]
    public void DelFile_Serialise_Deserialise_BitsetPreserved()
    {
        var filePath = System.IO.Path.Combine(_fixture.Path, "delfile.del");
        var liveDocs = new LiveDocs(1000);
        var deletedIds = new HashSet<int>();

        var rng = new Random(42);
        while (deletedIds.Count < 300)
            deletedIds.Add(rng.Next(1000));

        foreach (var id in deletedIds)
            liveDocs.Delete(id);

        LiveDocs.Serialise(filePath, liveDocs);
        var restored = LiveDocs.Deserialise(filePath, 1000);

        for (int i = 0; i < 1000; i++)
            Assert.Equal(liveDocs.IsLive(i), restored.IsLive(i));
    }

    [Fact(DisplayName = "Vec File: Round-trip Float Vectors Restored Exactly")]
    public void VecFile_RoundTrip_FloatVectorsRestoredExactly()
    {
        var filePath = System.IO.Path.Combine(_fixture.Path, "vecfile");
        var vectors = new ReadOnlyMemory<float>[50];
        var vectorArrays = new float[50][];
        var rng = new Random(42);

        for (int i = 0; i < 50; i++)
        {
            vectorArrays[i] = new float[128];
            for (int j = 0; j < 128; j++)
                vectorArrays[i][j] = (float)rng.NextDouble();
            vectors[i] = vectorArrays[i];
        }

        VectorWriter.Write(filePath + ".vec", vectors);
        using (var input = new Rowles.LeanCorpus.Store.IndexInput(filePath + ".vec"))
        using (var frame = CodecFileReader.Open(input, CodecCatalog.Default.GetFile("leancorpus.vectors.float32")))
        {
            Assert.Equal(CodecFileWriter.CurrentFrameVersion, frame.Metadata.FrameVersion);
            Assert.Equal(CodecConstants.VectorVersion, frame.Metadata.FormatVersion);
            frame.ValidateChecksum();
        }
        using var reader = VectorReader.Open(filePath + ".vec");

        for (int i = 0; i < 50; i++)
        {
            var restored = reader.ReadVector(i);
            Assert.Equal(vectorArrays[i], restored);
        }
    }

    [Fact(DisplayName = "Vec File: Production Reader Reads Legacy Envelope")]
    public void VecFile_ProductionReaderReadsLegacyEnvelope()
    {
        string canonicalPath = System.IO.Path.Combine(_fixture.Path, "vec_legacy_source.vec");
        string legacyPath = System.IO.Path.Combine(_fixture.Path, "vec_legacy_fixture.vec");
        VectorWriter.Write(canonicalPath, [new float[] { 1f, 2f, 3f }]);

        byte[] body;
        using (var input = new Rowles.LeanCorpus.Store.IndexInput(canonicalPath))
        using (var frame = CodecFileReader.Open(input, CodecCatalog.Default.GetFile("leancorpus.vectors.float32")))
            body = frame.ReadBody();

        using (var output = new Rowles.LeanCorpus.Store.IndexOutput(legacyPath))
            CodecFileHeader.Write(output, CodecFormats.Vectors, body);

        using var reader = VectorReader.Open(legacyPath);
        Assert.Equal([1f, 2f, 3f], reader.ReadVector(0));
    }

    private static void WriteVarInt(BinaryWriter writer, int value)
    {
        uint v = (uint)value;
        while (v >= 0x80)
        {
            writer.Write((byte)(v | 0x80));
            v >>= 7;
        }
        writer.Write((byte)v);
    }
}
