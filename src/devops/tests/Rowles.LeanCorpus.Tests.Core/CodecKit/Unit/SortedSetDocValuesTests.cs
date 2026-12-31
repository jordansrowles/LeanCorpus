using System.Buffers;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Contains unit tests for sorted-set DocValues.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class SortedSetDocValuesTests : IDisposable
{
    private readonly string _dir = RepositoryTemporaryStorage.NewPath("tests", "ll-dss-");

    public SortedSetDocValuesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    /// <summary>
    /// Verifies repeated values round-trip as distinct sorted values per document.
    /// </summary>
    [Fact(DisplayName = "Roundtrip: Repeated Values Are Distinct And Sorted")]
    public void Roundtrip_RepeatedValues_AreDistinctAndSorted()
    {
        var path = Path.Combine(_dir, "tags.dss");
        IReadOnlyList<string>?[] tags =
        [
            ["bravo", "alpha", "alpha"],
            null,
            ["charlie", "alpha"]
        ];
        var fields = new Dictionary<string, IReadOnlyList<string>?[]>
        {
            ["tag"] = tags
        };

        SortedSetDocValuesWriter.Write(path, fields, 3);
        var result = SortedSetDocValuesReader.Read(path);

        Assert.Equal(["alpha", "bravo"], result["tag"][0]);
        Assert.Empty(result["tag"][1]);
        Assert.Equal(["alpha", "charlie"], result["tag"][2]);
    }

    /// <summary>
    /// Verifies missing optional sidecar files are treated as empty.
    /// </summary>
    [Fact(DisplayName = "Read: Missing File Returns Empty")]
    public void Read_MissingFile_ReturnsEmpty()
    {
        var result = SortedSetDocValuesReader.Read(Path.Combine(_dir, "missing.dss"));
        Assert.Empty(result);
    }

    /// <summary>
    /// Verifies the field block matches the reference encoding: ordinal-sorted terms and each
    /// document's distinct values as ascending ordinals, for empty, null, single, repeated and short columns.
    /// </summary>
    [Theory(DisplayName = "WriteFieldBlock: Matches Reference Encoding")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void WriteFieldBlock_MatchesReferenceEncoding(int seed)
    {
        var random = new Random(seed); // NOSONAR S2245: deterministic test data
        const int docCount = 600;
        string[] vocabulary = ["", "a", "A", "b", "é", "é", "😀", "zeta", "alpha", "Alpha", "beta"];
        var values = new IReadOnlyList<string>?[docCount - 7];
        for (int docId = 0; docId < values.Length; docId++)
        {
            int count = random.Next(5) switch { 0 => -1, 1 => 0, 2 => 1, _ => random.Next(2, 9) };
            if (count < 0)
                continue;
            var document = new List<string>(count);
            for (int i = 0; i < count; i++)
                document.Add(random.Next(12) == 0 ? null! : vocabulary[random.Next(vocabulary.Length)]);
            values[docId] = document;
        }

        var actual = new ArrayBufferWriter<byte>();
        SortedSetDocValuesWriter.WriteFieldBlock(actual, "tag", MultiValueColumn<string>.From(values, docCount));

        Assert.Equal(WriteReferenceFieldBlock("tag", values, docCount), actual.WrittenSpan.ToArray());
    }

    private static byte[] WriteReferenceFieldBlock(string fieldName, IReadOnlyList<string>?[] values, int docCount)
    {
        var perDoc = new string[docCount][];
        for (int docId = 0; docId < docCount; docId++)
        {
            perDoc[docId] = docId < values.Length && values[docId] is { } source
                ? source.Where(static value => value is not null).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                : [];
        }

        string[] terms = perDoc.SelectMany(static document => document).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var ordinals = terms.Select(static (term, ordinal) => (term, ordinal)).ToDictionary(static pair => pair.term, static pair => pair.ordinal, StringComparer.Ordinal);

        var output = new ArrayBufferWriter<byte>();
        output.WriteString(fieldName);
        output.WriteInt32(docCount);
        output.WriteInt32(terms.Length);
        foreach (string term in terms)
            output.WriteString(term);
        int start = 0;
        foreach (string[] document in perDoc)
        {
            output.WriteInt32(start);
            start += document.Length;
        }
        output.WriteInt32(start);
        output.WriteInt32(start);
        foreach (string[] document in perDoc)
        {
            foreach (string value in document)
                output.Write7BitEncodedInt(ordinals[value]);
        }

        return output.WrittenSpan.ToArray();
    }
}
