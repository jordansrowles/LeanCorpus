using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using System.Text;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Gap coverage for <see cref="TermDictionaryReader"/> header validation,
/// disposal, and small v2 dictionary lookups.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class TermDictionaryReaderGapsTests : IDisposable
{
    private readonly string _dir;

    public TermDictionaryReaderGapsTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_tdr_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    [Theory(DisplayName = "TermDictionaryReader: Open rejects files that another version or program wrote")]
    [InlineData(new byte[] { 0x78, 0x56, 0x34, 0x12, 1 }, CodecFileErrorCode.UnsupportedFormatVersion)]
    [InlineData(new byte[] { 99, 0 }, CodecFileErrorCode.UnsupportedFormatVersion)]
    [InlineData(new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, CodecFileErrorCode.UnsupportedFormatVersion)]
    public void Open_OtherContent_ThrowsInvalidDataException(byte[] content, CodecFileErrorCode expected)
    {
        var path = Path.Combine(_dir, "other.dic");
        File.WriteAllBytes(path, content);

        Assert.Equal(expected, Assert.Throws<CodecFileException>(() => TermDictionaryReader.Open(path)).ErrorCode);
    }

    [Fact(DisplayName = "TermDictionaryReader: Open rejects a changed mark or version in the common frame")]
    public void Open_ChangedFrame_ThrowsInvalidDataException()
    {
        var path = WriteDictionary();
        byte[] content = File.ReadAllBytes(path);
        int version = content.AsSpan().IndexOf("leancorpus.term-dictionary"u8) - 8;
        foreach (int at in new[] { 0, 1, 2, 3, version })
        {
            byte[] changed = [.. content];
            changed[at] ^= 0x40;
            File.WriteAllBytes(path, changed);

            Assert.Throws<CodecFileException>(() => TermDictionaryReader.Open(path));
        }
    }

    [Fact(DisplayName = "TermDictionaryReader: V2 Exact Lookup Returns Offset")]
    public void V2ExactLookup_ReturnsOffset()
    {
        var path = WriteDictionary();
        using var reader = TermDictionaryReader.Open(path);
        string term = string.Concat("body", "\0", "alpha");

        bool found = reader.TryGetPostingsOffset(term, out long offset);

        Assert.True(found);
        Assert.Equal(11L, offset);
    }

    [Fact(DisplayName = "TermDictionaryReader: V2 Missing Lookup Returns False")]
    public void V2MissingLookup_ReturnsFalse()
    {
        var path = WriteDictionary();
        using var reader = TermDictionaryReader.Open(path);

        bool found = reader.TryGetPostingsOffset("body\0missing", out long offset);

        Assert.False(found);
        Assert.Equal(0L, offset);
    }

    [Fact(DisplayName = "TermDictionaryReader: V2 Enumerate All Terms Returns Sorted Entries")]
    public void V2EnumerateAllTerms_ReturnsSortedEntries()
    {
        var path = WriteDictionary();
        using var reader = TermDictionaryReader.Open(path);

        var entries = reader.EnumerateAllTerms();

        Assert.Equal(3, entries.Count);
        Assert.Equal("body\0alpha", entries[0].Term);
        Assert.Equal(11L, entries[0].Offset);
        Assert.Equal("body\0beta", entries[1].Term);
        Assert.Equal(22L, entries[1].Offset);
        Assert.Equal("title\0alpha", entries[2].Term);
        Assert.Equal(33L, entries[2].Offset);
    }

    [Fact(DisplayName = "TermDictionaryReader: Dispose Is Idempotent")]
    public void Dispose_IsIdempotent()
    {
        var path = WriteDictionary();
        var reader = TermDictionaryReader.Open(path);

        reader.Dispose();
        var ex = Record.Exception(reader.Dispose);

        Assert.Null(ex);
    }

    [Fact(DisplayName = "TermDictionaryReader: A V1 dictionary without an envelope is rejected")]
    public void V1Dictionary_IsRejected()
    {
        var path = WriteV1Dictionary(
            "v1_rejected",
            ("body\0alpha", 11L),
            ("body\0beta", 22L));

        var ex = Assert.Throws<CodecFileException>(() => TermDictionaryReader.Open(path));
        Assert.Equal(CodecFileErrorCode.InvalidBodyLength, ex.ErrorCode);
    }

    private string WriteDictionary()
    {
        var path = Path.Combine(_dir, "tiny.dic");
        var terms = new List<string>
        {
            "body\0alpha",
            "body\0beta",
            "title\0alpha"
        };
        var offsets = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["body\0alpha"] = 11L,
            ["body\0beta"] = 22L,
            ["title\0alpha"] = 33L
        };

        TermDictionaryWriter.Write(path, terms, offsets);
        return path;
    }

    private string WriteV1Dictionary(string name, params (string Term, long Offset)[] entries)
    {
        var path = Path.Combine(_dir, name + ".dic");
        var sortedEntries = entries.OrderBy(entry => entry.Term, StringComparer.Ordinal).ToArray();

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(fs, Encoding.UTF8);
        writer.Write((byte)1);
        writer.Write((byte)0);
        writer.Write(1);
        WriteV1Entry(writer, "skip\0ignored", -1L);

        foreach (var (term, offset) in sortedEntries)
            WriteV1Entry(writer, term, offset);

        return path;
    }

    private static void WriteV1Entry(BinaryWriter writer, string term, long offset)
    {
        var bytes = Encoding.UTF8.GetBytes(term);
        writer.Write(bytes.Length);
        writer.Write(bytes);
        writer.Write(offset);
    }
}
