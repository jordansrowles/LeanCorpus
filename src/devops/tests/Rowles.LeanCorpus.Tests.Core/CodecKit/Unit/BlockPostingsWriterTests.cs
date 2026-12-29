using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Contains unit tests for Block Postings Writer.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class BlockPostingsWriterTests : IDisposable
{
    private readonly string _tempDir;

    public BlockPostingsWriterTests()
    {
        _tempDir = RepositoryTemporaryStorage.NewPath("tests", "leancorpus_bpw_");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_tempDir);
    }

    /// <param name="count">The count value for the test case.</param>
    [Theory(DisplayName = "Round-trip: Write Then Read Back Doc IDs Match")]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(256)]
    [InlineData(10000)]
    public void RoundTrip_WriteThenReadBack_DocIdsMatch(int count)
    {
        int[] docIds = [.. Enumerable.Range(0, count).Select(static i => i * 3 + 1 + i % 2)];

        var (path, metadata) = Write($"test_{count}.doc", docIds.Select(static doc => (doc, 1)));

        Assert.Equal(count, metadata.DocFreq);
        Assert.Equal(count == 1 ? docIds[0] : -1, metadata.SingletonDocId);
        Assert.Equal(docIds.Select(static doc => (doc, 1)), Read(path, metadata));
    }

    [Fact(DisplayName = "Round-trip: Frequencies Preserved")]
    public void RoundTrip_FrequenciesPreserved()
    {
        // Two packed blocks and a tail. One frequency is large, so its block needs more bits.
        (int, int)[] postings = [.. Enumerable.Range(0, 300).Select(static i => (i, i == 150 ? 70_000 : i % 5 + 1))];

        var (path, metadata) = Write("freq_test.doc", postings);

        Assert.Equal(postings, Read(path, metadata));
    }

    [Fact(DisplayName = "Skip Data: Written For Full Blocks")]
    public void SkipData_WrittenForFullBlocks()
    {
        const int Count = 5000; // 39 full blocks and a tail of 8
        var (path, metadata) = Write("skip_test.doc", Enumerable.Range(0, Count).Select(static i => (i * 2, i / 128 + 1)));

        using var input = new IndexInput(path);
        using var postings = BlockPostingsEnum.Create(input, metadata.DocStartOffset, metadata.SkipOffset, metadata.DocFreq);
        var entries = postings.SkipEntries.ToArray();

        Assert.Equal(Enumerable.Range(1, 39).Select(static block => (block * 128 - 1) * 2), entries.Select(static entry => entry.LastDocId));
        Assert.Equal(Enumerable.Range(1, 39), entries.Select(static entry => (int)entry.MaxFreqInBlock));
        Assert.Equal(0, entries[0].DocByteOffset);
        Assert.Equal(entries.Select(static entry => entry.DocByteOffset).Distinct().Order(), entries.Select(static entry => entry.DocByteOffset));
        Assert.Equal(9000, postings.Advance(8999));
        Assert.Equal(4500 / 128 + 1, postings.Freq);
    }

    [Fact(DisplayName = "Singleton: Doc Freq One")]
    public void Singleton_DocFreqOne()
    {
        var docPath = Path.Combine(_tempDir, "singleton.doc");

        TermPostingMetadata meta;
        using (var docOut = new IndexOutput(docPath))
        {
            using var writer = new BlockPostingsWriter(docOut);
            writer.StartTerm();
            writer.AddPosting(42, 3);
            meta = writer.FinishTerm();
        }

        Assert.Equal(1, meta.DocFreq);
        Assert.Equal(42, meta.SingletonDocId);
    }

    [Fact(DisplayName = "Multiple Terms: Independent Metadata")]
    public void MultipleTerms_IndependentMetadata()
    {
        (int, int)[] first = [.. Enumerable.Range(0, 150).Select(static i => (i, 1))];
        (int, int)[] second = [.. Enumerable.Range(200, 300).Select(static i => (i, 2))];
        var path = Path.Combine(_tempDir, "multi_term.doc");
        TermPostingMetadata one, two;
        using (var output = new IndexOutput(path))
        {
            using var writer = new BlockPostingsWriter(output);
            one = WriteTerm(writer, first);
            two = WriteTerm(writer, second);
        }

        Assert.Equal(150, one.DocFreq);
        Assert.Equal(300, two.DocFreq);
        Assert.Equal(first, Read(path, one));
        Assert.Equal(second, Read(path, two));
    }

    [Fact(DisplayName = "Large Scale: 100 K Postings Completes Without Error")]
    public void LargeScale_100KPostings_CompletesWithoutError()
    {
        var docPath = Path.Combine(_tempDir, "large.doc");

        TermPostingMetadata meta;
        using (var docOut = new IndexOutput(docPath))
        {
            using var writer = new BlockPostingsWriter(docOut);
            writer.StartTerm();
            for (int i = 0; i < 100_000; i++)
                writer.AddPosting(i * 2, 1); // even doc IDs
            meta = writer.FinishTerm();
        }

        Assert.Equal(100_000, meta.DocFreq);
        // 100K/128 = 781 full blocks + 32 tail
        Assert.True(meta.SkipOffset > 0);
    }

    private (string Path, TermPostingMetadata Metadata) Write(string name, IEnumerable<(int Doc, int Freq)> postings)
    {
        var path = Path.Combine(_tempDir, name);
        using var output = new IndexOutput(path);
        using var writer = new BlockPostingsWriter(output);
        return (path, WriteTerm(writer, postings));
    }

    private static TermPostingMetadata WriteTerm(BlockPostingsWriter writer, IEnumerable<(int Doc, int Freq)> postings)
    {
        writer.StartTerm();
        foreach (var (doc, freq) in postings)
            writer.AddPosting(doc, freq);
        return writer.FinishTerm();
    }

    private static List<(int Doc, int Freq)> Read(string path, TermPostingMetadata metadata)
    {
        using var input = new IndexInput(path);
        using var postings = BlockPostingsEnum.Create(input, metadata.DocStartOffset, metadata.SkipOffset, metadata.DocFreq);
        var read = new List<(int, int)>();
        while (postings.NextDoc() != BlockPostingsEnum.NoMoreDocs)
            read.Add((postings.DocId, postings.Freq));
        return read;
    }
}
