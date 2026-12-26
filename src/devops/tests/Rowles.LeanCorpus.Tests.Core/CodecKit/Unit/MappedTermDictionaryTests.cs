using System.Text;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>A term dictionary is read from the mapped file, without copying it into memory.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class MappedTermDictionaryTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Fact(DisplayName = "Term Dictionary: Opening one does not copy it")]
    public void Open_DoesNotCopy()
    {
        // Numbers in a row share nearly all their digits, so spread them out for a file of some size.
        string[] terms = [.. Enumerable.Range(1, 50_000).Select(static i => $"body\0{i * 2_654_435_761L % 4_294_967_296L:x8}").Order(StringComparer.Ordinal)];
        string path = Path.Combine(fixture.Path, "large.dic");
        TermDictionaryWriter.Write(path, [.. terms], terms.ToDictionary(static term => term, static _ => 5L));
        long length = new FileInfo(path).Length;
        Assert.True(length > 200_000, $"The file has {length} bytes.");
        TermDictionaryReader.Open(path).Dispose(); // So that what is made once does not count.

        long before = GC.GetAllocatedBytesForCurrentThread();
        using var dictionary = TermDictionaryReader.Open(path);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(dictionary.TryGetPostingsOffset(terms[777], out _));
        Assert.True(allocated < length / 10, $"Opening {length} bytes allocated {allocated}.");
    }

    [Fact(DisplayName = "Term Dictionary: The mapped file and a copy in memory give the same answers")]
    public void MappedAndCopied_GiveTheSameAnswers()
    {
        string path = Write(3_000, out var terms);
        using var dictionary = TermDictionaryReader.Open(path);
        FstReader copy;
        using (var input = new IndexInput(path))
        using (var frame = CodecFileReader.OpenSupported(input, CodecCatalog.Default.GetFile("leancorpus.term-dictionary.data")))
            copy = FstReader.Open(frame.ReadBody());

        Assert.Equal(terms, dictionary.EnumerateAllTerms().Select(static term => (term.Term, term.Offset)));
        Assert.Equal(copy.EnumerateAll().Select(static term => (Encoding.UTF8.GetString(term.Key), term.Output)), dictionary.EnumerateAllTerms());
        foreach (var (term, offset) in terms)
        {
            Assert.True(dictionary.TryGetPostingsOffset(term, out long found));
            Assert.Equal(offset, found);
            Assert.False(dictionary.TryGetPostingsOffset(term + "~", out _));
        }

        string[] bare = [.. terms.Select(static term => term.Term["body\0".Length..])];
        string[] Bare(IEnumerable<(string Term, long Offset)> found) => [.. found.Select(static term => term.Term["body\0".Length..]).Order(StringComparer.Ordinal)];
        Assert.Equal(bare.Where(static term => term.StartsWith("t12", StringComparison.Ordinal)), Bare(dictionary.GetTermsWithPrefix("body\0t12")));
        Assert.Equal(bare.Where(static term => Regex.IsMatch(term, "^t.*9.$", RegexOptions.None, TimeSpan.FromSeconds(10))), Bare(dictionary.GetTermsMatching("body\0", "t*9?")));
        Assert.Equal(bare.Where(static term => term.Contains("77", StringComparison.Ordinal)), Bare(dictionary.GetTermsContaining("body\0", "77")));
        Assert.Contains("t12", dictionary.GetFuzzyMatches("body\0", "t1x", 1).Select(static term => term.Term["body\0".Length..]));
    }

    [Fact(DisplayName = "Term Dictionary: A damaged byte is found on opening, and the file is closed")]
    public void DamagedFile_IsRefusedAndClosed()
    {
        string path = Write(1_000, out _);
        byte[] bytes = File.ReadAllBytes(path);
        for (int i = bytes.Length / 2; i < bytes.Length; i += bytes.Length / 7)
        {
            byte[] damaged = [.. bytes];
            damaged[i] ^= 0x10;
            File.WriteAllBytes(path, damaged);
            Assert.ThrowsAny<IOException>(() => TermDictionaryReader.Open(path));
            // Windows refuses this while the file is mapped.
            File.Delete(path);
        }
    }

    [Fact(DisplayName = "Term Dictionary: A closed one refuses lookups")]
    public void Closed_RefusesLookups()
    {
        string path = Write(100, out _);
        var dictionary = TermDictionaryReader.Open(path);
        dictionary.Dispose();
        dictionary.Dispose();
        Assert.Throws<ObjectDisposedException>(() => dictionary.TryGetPostingsOffset("body\0t7", out _));
        Assert.Throws<ObjectDisposedException>(() => dictionary.GetTermsWithPrefix("body\0t"));
        File.Delete(path);
    }

    private string Write(int count, out List<(string Term, long Offset)> terms)
    {
        string path = Path.Combine(fixture.Path, $"{Guid.NewGuid():N}.dic");
        // Several offsets are zero or repeat, and some words hold characters of two and four bytes.
        terms = [.. Enumerable.Range(0, count).Select(static i => i % 50 == 3 ? $"body\0té{i}" : i % 50 == 4 ? $"body\0😀{i}" : $"body\0t{i}")
            .Order(StringComparer.Ordinal).Select(static (term, i) => (term, i / 3 * 11L))];
        TermDictionaryWriter.Write(path, [.. terms.Select(static term => term.Term)], terms.ToDictionary(static term => term.Term, static term => term.Offset));
        return path;
    }
}
