using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Contains unit tests for Block Postings Enum.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class BlockPostingsEnumTests : IDisposable
{
    private readonly string _tempDir;

    public BlockPostingsEnumTests()
    {
        _tempDir = RepositoryTemporaryStorage.NewPath("tests", "leancorpus_bpe_");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_tempDir);
    }

    private (string docPath, TermPostingMetadata meta) WritePostings(
        int[] docIds, int[] freqs, byte version = PostingsFileHeader.V5)
    {
        var docPath = Path.Combine(_tempDir, $"test_{Guid.NewGuid():N}.doc");
        TermPostingMetadata meta;
        using (var docOut = new IndexOutput(docPath))
        {
            using var writer = new BlockPostingsWriter(docOut, version);
            writer.StartTerm();
            for (int i = 0; i < docIds.Length; i++)
                writer.AddPosting(docIds[i], freqs[i]);
            meta = writer.FinishTerm();
        }
        return (docPath, meta);
    }

    /// <summary>
    /// Verifies the Next Doc: Returns All Doc IDs scenario.
    /// </summary>
    /// <param name="count">The count value for the test case.</param>
    [Theory(DisplayName = "Next Doc: Returns All Doc IDs")]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(256)]
    [InlineData(1000)]
    public void NextDoc_ReturnsAllDocIds(int count)
    {
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i * 3; // gaps of 3
            freqs[i] = 1;
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        var result = new List<int>();
        int doc;
        while ((doc = pe.NextDoc()) != BlockPostingsEnum.NoMoreDocs)
            result.Add(doc);

        Assert.Equal(docIds, result.ToArray());
    }

    /// <summary>
    /// Verifies the Freq: Round Trips scenario.
    /// </summary>
    /// <param name="count">The count value for the test case.</param>
    [Theory(DisplayName = "Freq: Round Trips")]
    [InlineData(1)]
    [InlineData(128)]
    [InlineData(200)]
    public void Freq_RoundTrips(int count)
    {
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i;
            freqs[i] = (i % 5) + 1; // 1..5
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        var resultFreqs = new List<int>();
        while (pe.NextDoc() != BlockPostingsEnum.NoMoreDocs)
            resultFreqs.Add(pe.Freq);

        Assert.Equal(freqs, resultFreqs.ToArray());
    }

    /// <summary>
    /// Verifies the Advance: Skips To Target scenario.
    /// </summary>
    [Fact(DisplayName = "Advance: Skips To Target")]
    public void Advance_SkipsToTarget()
    {
        int count = 500;
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i * 2; // even: 0, 2, 4, ..., 998
            freqs[i] = 1;
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        // Advance to doc 400 (exists at index 200)
        int doc = pe.Advance(400);
        Assert.Equal(400, doc);

        // Advance to doc 801 → should land on 802
        doc = pe.Advance(801);
        Assert.Equal(802, doc);

        // Advance past all → NoMoreDocs
        doc = pe.Advance(9999);
        Assert.Equal(BlockPostingsEnum.NoMoreDocs, doc);
    }

    /// <summary>
    /// Verifies lists longer than 4,096 blocks, whose later blocks were once decoded as tails.
    /// </summary>
    /// <param name="count">The count value for the test case.</param>
    [Theory(DisplayName = "Long Lists: Return Every Doc And Frequency")]
    [InlineData(4096 * 128)]
    [InlineData(4096 * 128 + 1)]
    [InlineData(4097 * 128)]
    [InlineData(4097 * 128 + 1)]
    [InlineData(5000 * 128 + 77)]
    public void LongLists_ReturnEveryDocAndFrequency(int count)
    {
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i * 2 + i % 2;
            freqs[i] = i % 7 + 1;
        }

        var (docPath, meta) = WritePostings(docIds, freqs);
        using var input = new IndexInput(docPath);

        using (var all = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq))
        {
            var readDocIds = new List<int>(count);
            var readFreqs = new List<int>(count);
            while (all.NextDoc() != BlockPostingsEnum.NoMoreDocs)
            {
                readDocIds.Add(all.DocId);
                readFreqs.Add(all.Freq);
            }
            Assert.True(docIds.AsSpan().SequenceEqual(readDocIds.ToArray()));
            Assert.True(freqs.AsSpan().SequenceEqual(readFreqs.ToArray()));
        }

        foreach (int index in new[] { 4095 * 128, 4096 * 128 - 1, 4096 * 128, 4096 * 128 + 5, count - 1 })
        {
            if (index >= count)
                continue;
            using var seek = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);
            Assert.Equal(docIds[index], seek.Advance(docIds[index]));
            Assert.Equal(freqs[index], seek.Freq);
            Assert.Equal(index + 1 < count ? docIds[index + 1] : BlockPostingsEnum.NoMoreDocs, seek.NextDoc());
        }
    }

    /// <summary>
    /// Verifies that a skip count larger than the posting list allows is rejected before it is used.
    /// </summary>
    [Fact(DisplayName = "Create: Rejects Skip Count Above Document Frequency")]
    public void Create_RejectsSkipCountAboveDocumentFrequency()
    {
        int[] docIds = [.. Enumerable.Range(0, 256)];
        var (docPath, meta) = WritePostings(docIds, [.. docIds.Select(static _ => 1)]);
        using var input = new IndexInput(docPath);

        Assert.Throws<InvalidDataException>(() =>
            BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, docFreq: 255));
    }

    /// <summary>
    /// Verifies the Advance: Within Current Block scenario.
    /// </summary>
    [Fact(DisplayName = "Advance: Within Current Block")]
    public void Advance_WithinCurrentBlock()
    {
        int count = 128; // exactly one block
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i * 10;
            freqs[i] = 1;
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        // Move into the block first
        pe.NextDoc(); // doc 0
        Assert.Equal(0, pe.DocId);

        // Advance within the same block
        int doc = pe.Advance(500);
        Assert.Equal(500, doc);

        doc = pe.Advance(1270);
        Assert.Equal(1270, doc);
    }

    /// <summary>
    /// Verifies the Advance: Across Multiple Blocks scenario.
    /// </summary>
    [Fact(DisplayName = "Advance: Across Multiple Blocks")]
    public void Advance_AcrossMultipleBlocks()
    {
        int count = 10_000;
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i;
            freqs[i] = 1;
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        // Jump to different blocks
        Assert.Equal(5000, pe.Advance(5000));
        Assert.Equal(7777, pe.Advance(7777));
        Assert.Equal(9999, pe.Advance(9999));
        Assert.Equal(BlockPostingsEnum.NoMoreDocs, pe.Advance(10000));
    }

    /// <summary>
    /// Verifies the Empty Postings: Immediately Exhausted scenario.
    /// </summary>
    [Fact(DisplayName = "Empty Postings: Immediately Exhausted")]
    public void EmptyPostings_ImmediatelyExhausted()
    {
        // Create a posting with 0 docs (write header only)
        var docPath = Path.Combine(_tempDir, "empty.doc");
        TermPostingMetadata meta;
        using (var docOut = new IndexOutput(docPath))
        {
            using var writer = new BlockPostingsWriter(docOut);
            writer.StartTerm();
            meta = writer.FinishTerm();
        }

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        Assert.Equal(BlockPostingsEnum.NoMoreDocs, pe.NextDoc());
        Assert.True(pe.IsExhausted);
    }

    /// <summary>
    /// Verifies the Large Scale: 100 K All Docs Returned scenario.
    /// </summary>
    [Fact(DisplayName = "Large Scale: 100 K All Docs Returned")]
    public void LargeScale_100K_AllDocsReturned()
    {
        int count = 100_000;
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i * 2;
            freqs[i] = 1;
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        int resultCount = 0;
        int lastDoc = -1;
        int doc;
        while ((doc = pe.NextDoc()) != BlockPostingsEnum.NoMoreDocs)
        {
            Assert.True(doc > lastDoc, "Doc IDs must be strictly increasing");
            Assert.Equal(docIds[resultCount], doc);
            lastDoc = doc;
            resultCount++;
        }

        Assert.Equal(count, resultCount);
    }

    /// <summary>
    /// Verifies the Advance: To Exact Block Boundary scenario.
    /// </summary>
    [Fact(DisplayName = "Advance: To Exact Block Boundary")]
    public void Advance_ToExactBlockBoundary()
    {
        // 256 docs = exactly 2 blocks, advance to first doc of second block
        int count = 256;
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i;
            freqs[i] = 1;
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        // Advance to doc 128 (first doc of second block)
        int doc = pe.Advance(128);
        Assert.Equal(128, doc);
        Assert.Equal(1, pe.Freq);
    }

    /// <summary>
    /// Verifies the Singleton: Doc Freq One Round Trips scenario.
    /// </summary>
    [Fact(DisplayName = "Singleton: Doc Freq One Round Trips")]
    public void Singleton_DocFreqOne_RoundTrips()
    {
        var (docPath, meta) = WritePostings([42], [3]);

        Assert.Equal(1, meta.DocFreq);
        Assert.Equal(42, meta.SingletonDocId);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        Assert.Equal(42, pe.NextDoc());
        Assert.Equal(3, pe.Freq);
        Assert.Equal(BlockPostingsEnum.NoMoreDocs, pe.NextDoc());
    }

    [Fact(DisplayName = "Advance: Skipped blocks are never read")]
    public void Advance_SkippedBlocks_AreNeverRead()
    {
        int[] docIds = Enumerable.Range(0, 128 * 100).Select(static i => i * 3).ToArray();
        var (docPath, meta) = WritePostings(docIds, Enumerable.Repeat(1, docIds.Length).ToArray());

        // Ruin everything between the first and last tenths of the blocks. A cursor that walks
        // through them cannot decode them, so only one that jumps over them reaches the target.
        byte[] bytes = File.ReadAllBytes(docPath);
        int length = (int)(meta.SkipOffset - meta.DocStartOffset);
        bytes.AsSpan((int)meta.DocStartOffset + length / 10, length * 8 / 10).Fill(0xFF);
        File.WriteAllBytes(docPath, bytes);

        using var input = new IndexInput(docPath);
        int target = docIds[128 * 97 + 5];
        var skipping = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);
        Assert.Equal(target, skipping.Advance(target));

        var walking = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);
        bool reachedTarget = false;
        try
        {
            int doc;
            while ((doc = walking.NextDoc()) < target) { }
            reachedTarget = doc == target;
        }
        catch (InvalidDataException)
        {
            // Expected: the ruined blocks do not decode.
        }
        Assert.False(reachedTarget, "The damage must stop a cursor that reads every block.");
    }

    /// <summary>
    /// Verifies the Advance: Binary Search Skip Correct At All Scales scenario.
    /// </summary>
    /// <param name="count">The count value for the test case.</param>
    [Theory(DisplayName = "Advance: Binary Search Skip Correct At All Scales")]
    [InlineData(128)]    // 1 full block, no skip binary search
    [InlineData(256)]    // 2 blocks
    [InlineData(1024)]   // 8 blocks
    [InlineData(10_000)] // 78 blocks — binary search is meaningful
    [InlineData(100_000)]// 781 blocks — binary search critical
    public void Advance_BinarySearchSkip_CorrectAtAllScales(int count)
    {
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i * 3; // gaps of 3
            freqs[i] = 1;
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        // Advance to various targets across the entire range
        int maxDocId = (count - 1) * 3;
        int[] targets = [0, 3, 126, 384, count / 2 * 3, (count - 2) * 3, (count - 1) * 3];
        foreach (int target in targets)
        {
            if (target > maxDocId) continue;
            pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);
            int doc = pe.Advance(target);
            Assert.Equal(target, doc);
        }

        // Advance to a value between entries (should land on next entry)
        pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);
        int midTarget = (count / 2) * 3 + 1; // between two entries
        int expected = ((count / 2) + 1) * 3;
        int result = pe.Advance(midTarget);
        Assert.Equal(expected, result);

        // Advance past end
        pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);
        Assert.Equal(BlockPostingsEnum.NoMoreDocs, pe.Advance(count * 3 + 1));
    }

    /// <summary>
    /// Verifies the Advance: Sequential Skips Across Many Blocks scenario.
    /// </summary>
    [Fact(DisplayName = "Advance: Sequential Skips Across Many Blocks")]
    public void Advance_SequentialSkips_AcrossManyBlocks()
    {
        // Simulates BooleanQuery follower advancement pattern:
        // leader iterates, followers call Advance() repeatedly
        int count = 5000;
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i * 2;
            freqs[i] = 1;
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        // Simulate follower: advance to every 100th doc ID
        for (int target = 0; target < count * 2; target += 200)
        {
            int doc = pe.Advance(target);
            Assert.Equal(target, doc);
        }
    }

    /// <summary>
    /// Verifies the Mixed Frequencies: Large Values scenario.
    /// </summary>
    [Fact(DisplayName = "Mixed Frequencies: Large Values")]
    public void MixedFrequencies_LargeValues()
    {
        int count = 300;
        var docIds = new int[count];
        var freqs = new int[count];
        for (int i = 0; i < count; i++)
        {
            docIds[i] = i * 100;
            freqs[i] = (i % 2 == 0) ? 1 : 1000; // alternating 1 and 1000
        }

        var (docPath, meta) = WritePostings(docIds, freqs);

        using var input = new IndexInput(docPath);
        var pe = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

        for (int i = 0; i < count; i++)
        {
            Assert.NotEqual(BlockPostingsEnum.NoMoreDocs, pe.NextDoc());
            Assert.Equal(docIds[i], pe.DocId);
            Assert.Equal(freqs[i], pe.Freq);
        }
        Assert.Equal(BlockPostingsEnum.NoMoreDocs, pe.NextDoc());
    }

    /// <summary>
    /// Verifies document numbers that overflow in the last block are refused, even when later ones wrap back to valid numbers.
    /// </summary>
    [Theory(DisplayName = "Tail Block: Overflowing Doc IDs Are Refused")]
    [InlineData(int.MaxValue, 1, 0)]
    [InlineData(int.MaxValue, int.MaxValue, 5)]
    [InlineData(5, int.MaxValue, int.MaxValue)]
    public void TailBlock_OverflowingDocIds_AreRefused(int first, int second, int third)
    {
        string path = Path.Combine(_tempDir, "tail.doc");
        long start, skip;
        using (var output = new IndexOutput(path))
        {
            start = output.Position;
            foreach (int value in new[] { 3, first, second, third, 0, 0, 0 }) // The count, the gaps and the frequencies.
                output.WriteVarInt(value);
            skip = output.Position;
            output.WriteInt32(0);
        }

        using var input = new IndexInput(path);
        Assert.Throws<InvalidDataException>(() =>
        {
            using var postings = BlockPostingsEnum.Create(input, start, skip, 3);
            postings.NextDoc();
        });
    }

    /// <summary>
    /// Readers reserve memory for as many documents as the term dictionary declares, so a small file must not be able
    /// to declare more than it holds.
    /// </summary>
    [Theory(DisplayName = "Create: A declared document count that the postings do not hold is refused")]
    [InlineData(300, 299)]
    [InlineData(300, 301)]
    [InlineData(300, 383)]
    [InlineData(300, 2_000_000_000)]
    [InlineData(5, 127)]
    [InlineData(5, 4)]
    public void Create_WrongDocumentCount_IsRefused(int written, int declared)
    {
        // The current layout leaves the count of the last block out, so there only a wrong number of blocks shows.
        byte[] versions = written / 128 == declared / 128 ? [PostingsFileHeader.V4] : [PostingsFileHeader.V4, PostingsFileHeader.V5];
        foreach (byte version in versions)
        {
            var (docPath, meta) = WritePostings([.. Enumerable.Range(0, written)], [.. Enumerable.Repeat(1, written)], version);
            using var input = new IndexInput(docPath);

            Assert.Throws<InvalidDataException>(() =>
            {
                using var postings = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, declared, false, version, streamHasFreqs: true);
                while (postings.NextDoc() != BlockPostingsEnum.NoMoreDocs)
                {
                }
            });
        }
    }

    [Theory(DisplayName = "Create: More skip entries than the file has room for are refused")]
    [InlineData(PostingsFileHeader.V4)]
    [InlineData(PostingsFileHeader.V5)]
    public void Create_SkipEntriesPastTheEnd_AreRefused(byte version)
    {
        const int Blocks = 10_000_000;
        var (docPath, meta) = WritePostings([1], [1], version);
        using (var file = new BinaryWriter(new FileStream(docPath, FileMode.Open, FileAccess.ReadWrite)))
        {
            file.BaseStream.Position = meta.SkipOffset;
            if (version == PostingsFileHeader.V4)
                file.Write(Blocks);
            else
                file.Write7BitEncodedInt(Blocks);
        }

        using var input = new IndexInput(docPath);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var exception = Assert.Throws<InvalidDataException>(() => BlockPostingsEnum.Create(
            input, meta.DocStartOffset, meta.SkipOffset, Blocks * PackedIntCodec.BlockSize, false, version, streamHasFreqs: true));
        Assert.Contains("do not fit in the file", exception.Message, StringComparison.Ordinal);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1 << 20);
    }

    [Fact(DisplayName = "Advance: Goes Straight To The Block, Without Reading Those Before It")]
    public void Advance_DoesNotReadTheBlocksBefore()
    {
        const int Blocks = 10;
        int[] docIds = [.. Enumerable.Range(0, Blocks * 128).Select(static i => i * 3)];
        var (docPath, meta) = WritePostings(docIds, [.. Enumerable.Repeat(1, docIds.Length)]);
        long second, last;
        using (var input = new IndexInput(docPath))
        {
            var skips = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq).SkipEntries;
            second = meta.DocStartOffset + skips[1].DocByteOffset;
            last = meta.DocStartOffset + skips[^1].DocByteOffset;
        }

        byte[] bytes = File.ReadAllBytes(docPath);
        bytes.AsSpan((int)second, (int)(last - second)).Fill(0xFF);
        File.WriteAllBytes(docPath, bytes);

        using var damaged = new IndexInput(docPath);
        var postings = BlockPostingsEnum.Create(damaged, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);
        int target = docIds[^5];
        Assert.Equal(target, postings.Advance(target));
        Assert.Equal(docIds[^4], postings.NextDoc());
    }

    [Theory(DisplayName = "Create: Passes Over The Offsets Of Positions")]
    [InlineData(300)]
    [InlineData(5000)]
    public void Create_WithPositionOffsets_ReadsTheSamePostings(int count)
    {
        int[] docIds = [.. Enumerable.Range(0, count).Select(static i => i * 3)];
        var (docPath, meta) = WritePostings(docIds, [.. docIds.Select(static id => id % 7 + 1)], PostingsFileHeader.V4);

        // Each entry has a document, an offset, the offset in another file, the highest frequency and the norm.
        byte[] bytes = File.ReadAllBytes(docPath);
        int entries = (int)meta.SkipOffset + sizeof(int);
        using (var output = File.Create(docPath + "2"))
        {
            output.Write(bytes, 0, entries);
            for (int i = 0; i < count / 128; i++)
            {
                output.Write(bytes, entries + i * 15, 12);
                output.Write(BitConverter.GetBytes(long.MaxValue - i));
                output.Write(bytes, entries + i * 15 + 12, 3);
            }
        }

        Assert.Equal(Read(docPath, false), Read(docPath + "2", true));

        (int, int)[] Read(string path, bool hasPositions)
        {
            using var input = new IndexInput(path);
            using var postings = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq, hasPositions, PostingsFileHeader.V4, streamHasFreqs: true);
            var read = new List<(int, int)>();
            while (postings.NextDoc() != BlockPostingsEnum.NoMoreDocs)
                read.Add((postings.DocId, postings.Freq));
            Assert.Equal(count, read.Count);
            foreach (var entry in postings.SkipEntries)
                Assert.InRange(entry.MaxFreqInBlock, 1, 7);

            using var skipping = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq, hasPositions, PostingsFileHeader.V4, streamHasFreqs: true);
            Assert.Equal(docIds[^1], skipping.Advance(docIds[^1] - 1));
            return [.. read];
        }
    }
}
