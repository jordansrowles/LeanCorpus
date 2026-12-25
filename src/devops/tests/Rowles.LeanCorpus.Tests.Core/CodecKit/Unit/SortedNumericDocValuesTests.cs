using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Contains unit tests for sorted-numeric DocValues.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class SortedNumericDocValuesTests : IDisposable
{
    private readonly string _dir = RepositoryTemporaryStorage.NewPath("tests", "ll-dsn-");

    public SortedNumericDocValuesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    /// <summary>
    /// Verifies repeated numeric values round-trip sorted per document.
    /// </summary>
    [Fact(DisplayName = "Roundtrip: Repeated Numeric Values Are Sorted")]
    public void Roundtrip_RepeatedNumericValues_AreSorted()
    {
        var path = Path.Combine(_dir, "scores.dsn");
        IReadOnlyList<double>?[] scores =
        [
            [10, -2, 0],
            null,
            [3.5, 3.5, -7]
        ];
        var fields = new Dictionary<string, IReadOnlyList<double>?[]>
        {
            ["score"] = scores
        };

        SortedNumericDocValuesWriter.Write(path, fields, 3);
        var result = SortedNumericDocValuesReader.Read(path);

        Assert.Equal([-2, 0, 10], result["score"][0]);
        Assert.Empty(result["score"][1]);
        Assert.Equal([-7, 3.5, 3.5], result["score"][2]);
    }

    /// <summary>
    /// Verifies missing optional sidecar files are treated as empty.
    /// </summary>
    [Fact(DisplayName = "Read: Missing File Returns Empty")]
    public void Read_MissingFile_ReturnsEmpty()
    {
        var result = SortedNumericDocValuesReader.Read(Path.Combine(_dir, "missing.dsn"));
        Assert.Empty(result);
    }

    /// <summary>
    /// Verifies corrupt document offsets cannot silently skip stored values.
    /// </summary>
    [Fact(DisplayName = "Read: Invalid Initial Offset Throws")]
    public void Read_InvalidInitialOffset_Throws()
    {
        const string fieldName = "score";
        var path = Path.Combine(_dir, "corrupt.dsn");
        IReadOnlyList<double>?[] scores =
        [
            [1, 2]
        ];
        var fields = new Dictionary<string, IReadOnlyList<double>?[]>
        {
            [fieldName] = scores
        };

        SortedNumericDocValuesWriter.Write(path, fields, 1);
        OverwriteInt32(path, StartsOffset(path, fieldName), 1);

        CodecFileException corruption = Assert.Throws<CodecFileException>(() => SortedNumericDocValuesReader.Read(path));
        Assert.Equal(CodecFileErrorCode.SemanticValidationFailure, corruption.ErrorCode);
    }

    private static int StartsOffset(string path, string fieldName)
    {
        int byteCount = System.Text.Encoding.UTF8.GetByteCount(fieldName);
        return checked((int)ComputeBodyOffset(path)) + sizeof(int) + VarIntLength(byteCount) + byteCount + sizeof(int);
    }

    private static int VarIntLength(int value)
    {
        uint remaining = (uint)value;
        int length = 1;
        while (remaining >= 0x80)
        {
            remaining >>= 7;
            length++;
        }

        return length;
    }

    private static void OverwriteInt32(string path, int offset, int value)
    {
        var bytes = File.ReadAllBytes(path);
        BitConverter.TryWriteBytes(bytes.AsSpan(offset, sizeof(int)), value);
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>
    /// Verifies that a bits-per-value header larger than 64 is rejected.
    /// </summary>
    [Fact(DisplayName = "Read: BitsPerValue Above 64 Throws")]
    public void Read_BitsPerValueAbove64_Throws()
    {
        const string fieldName = "a";
        var path = Path.Combine(_dir, "bad-bits.dsn");
        SortedNumericDocValuesWriter.Write(path, new Dictionary<string, IReadOnlyList<double>?[]>
        {
            [fieldName] = [[1.0], [2.0]]
        }, 2);

        long offset = BitsPerValueByteOffset(path, fieldName, docCount: 2);
        OverwriteByte(path, offset, 65);

        CodecFileException corruption = Assert.Throws<CodecFileException>(() => SortedNumericDocValuesReader.Read(path));
        Assert.Equal(CodecFileErrorCode.SemanticValidationFailure, corruption.ErrorCode);
    }

    /// <summary>
    /// Verifies that a field declaring more packed bytes than the file contains is rejected.
    /// </summary>
    [Fact(DisplayName = "Read: Truncated Packed Data Throws")]
    public void Read_TruncatedPackedData_Throws()
    {
        const string fieldName = "a";
        var path = Path.Combine(_dir, "trunc.dsn");
        SortedNumericDocValuesWriter.Write(path, new Dictionary<string, IReadOnlyList<double>?[]>
        {
            [fieldName] = [[1.0], [2.0]]
        }, 2);

        // Keep the frame sound and end its body before the packed values, so only the body reader can notice.
        int packedStart = (int)(BitsPerValueByteOffset(path, fieldName, docCount: 2) + 1 - ComputeBodyOffset(path));
        var descriptor = CodecCatalog.Default.GetFile("leancorpus.doc-values.sorted-numeric");
        byte[] body;
        using (var input = new IndexInput(path))
        using (var frame = CodecFileReader.Open(input, descriptor))
            body = frame.ReadBody();
        CodecFileWriter.WriteAtomically(path, descriptor, durable: false, output => output.WriteBytes(body.AsSpan(0, packedStart)));

        var error = Assert.Throws<CodecFileException>(() => SortedNumericDocValuesReader.Read(path));
        Assert.Contains("packed values extends beyond the codec body", error.Message, StringComparison.Ordinal);
    }

    private static long BitsPerValueByteOffset(string path, string fieldName, int docCount)
    {
        int nameLen = System.Text.Encoding.UTF8.GetByteCount(fieldName);
        long bodyOffset = ComputeBodyOffset(path);
        // body: fieldCount(4) + nameLen varint(1) + name bytes + docCount(4) + starts((docCount+1)*4) + valueCount(4) + min(8) + bitsPerValue(1)
        return bodyOffset + 4 + 1 + nameLen + 4 + ((docCount + 1) * 4) + 4 + 8;
    }

    private static long ComputeBodyOffset(string path)
    {
        using var input = new IndexInput(path);
        using var frame = CodecFileReader.Open(input, CodecCatalog.Default.GetFile("leancorpus.doc-values.sorted-numeric"));
        return frame.Metadata.BodyStart;
    }

    private static void OverwriteByte(string path, long offset, byte value)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[offset] = value;
        File.WriteAllBytes(path, bytes);
    }
}
