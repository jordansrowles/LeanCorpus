using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>Tests for VarInt encoding, skip pointers, and prefetch on IndexInput/IndexOutput.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Scope(TestScope.Mutation)]
public sealed class VarIntAndSkipTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public VarIntAndSkipTests(TestDirectoryFixture fixture) => _fixture = fixture;

    private string FilePath(string name) => System.IO.Path.Combine(_fixture.Path, name);

    [Fact(DisplayName = "Write VarInt: Read VarInt Round Trips Small Values")]
    public void WriteVarInt_ReadVarInt_RoundTripsSmallValues()
    {
        var path = FilePath("varint_small.bin");
        using (var output = new IndexOutput(path))
        {
            output.WriteVarInt(0);
            output.WriteVarInt(1);
            output.WriteVarInt(127);
        }

        using var input = new IndexInput(path);
        Assert.Equal(0, input.ReadVarInt());
        Assert.Equal(1, input.ReadVarInt());
        Assert.Equal(127, input.ReadVarInt());
    }

    [Fact(DisplayName = "Write VarInt: Read VarInt Round Trips Large Values")]
    public void WriteVarInt_ReadVarInt_RoundTripsLargeValues()
    {
        var path = FilePath("varint_large.bin");
        int[] values = [128, 255, 16383, 16384, 2097151, int.MaxValue];

        using (var output = new IndexOutput(path))
        {
            foreach (var v in values)
                output.WriteVarInt(v);
        }

        using var input = new IndexInput(path);
        foreach (var expected in values)
            Assert.Equal(expected, input.ReadVarInt());
    }

    [Fact(DisplayName = "Write VarInt: Single Byte For Values Under 128")]
    public void WriteVarInt_SingleByte_ForValuesUnder128()
    {
        Assert.Equal((byte[])[0x00], Encoded(0));
        Assert.Equal((byte[])[0x7F], Encoded(127));
        Assert.Equal(2, Encoded(128).Length);
    }

    [Fact(DisplayName = "Write VarInt: Two Bytes For Values Up To 16383")]
    public void WriteVarInt_TwoBytes_ForValuesUpTo16383()
    {
        Assert.Equal((byte[])[0x80, 0x01], Encoded(128));
        Assert.Equal((byte[])[0xFF, 0x7F], Encoded(16383));
        Assert.Equal(3, Encoded(16384).Length);
    }

    [Fact(DisplayName = "VarInt: Every writer writes what every reader reads")]
    public void VarInt_WritersAndReadersAgree()
    {
        int[] values = [0, 1, 42, 127, 128, 1000, 16383, 16384, 100_000, int.MaxValue];
        var expected = new MemoryStream();
        using (var framework = new BinaryWriter(expected))
        {
            foreach (int value in values)
                framework.Write7BitEncodedInt(value);
        }

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var path = FilePath("varint_compat.bin");
        using (var output = new IndexOutput(path))
        {
            foreach (int value in values)
            {
                buffer.WriteVarInt(value);
                output.WriteVarInt(value);
            }
        }

        Assert.Equal(expected.ToArray(), buffer.WrittenSpan.ToArray());
        Assert.Equal(expected.ToArray(), File.ReadAllBytes(path));
        using var input = new IndexInput(path);
        Assert.Equal(values, values.Select(_ => input.ReadVarInt()));
    }

    [Fact(DisplayName = "Prefetch: Does Not Throw On Valid Input")]
    public void Prefetch_DoesNotThrow_OnValidInput()
    {
        var path = FilePath("prefetch_test.bin");
        var data = new byte[4096];
        new Random(42).NextBytes(data);
        File.WriteAllBytes(path, data);

        using var input = new IndexInput(path);
        // Prefetch is advisory — just verify it doesn't throw
        input.Prefetch();
        Assert.Equal(4096, input.Length);
    }

    [Fact(DisplayName = "Prefetch: Empty File Does Not Throw")]
    public void Prefetch_EmptyFile_DoesNotThrow()
    {
        var path = FilePath("prefetch_empty.bin");
        File.WriteAllBytes(path, []);

        using var input = new IndexInput(path);
        input.Prefetch();
        Assert.Equal(0, input.Length);
    }

    private byte[] Encoded(int value)
    {
        string path = FilePath("varint_" + value.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin");
        using (var output = new IndexOutput(path))
            output.WriteVarInt(value);
        return File.ReadAllBytes(path);
    }
}
