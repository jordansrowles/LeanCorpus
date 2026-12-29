using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Gap coverage for <see cref="StreamingPostingsMerger"/> using current-format
/// postings and term dictionary files.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class StreamingPostingsMergerTests : IDisposable
{
    private readonly string _dir;

    public StreamingPostingsMergerTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_spm_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    [Fact(DisplayName = "StreamingPostingsMerger: Single Source Copies Terms And Offsets")]
    public void Merge_SingleSource_CopiesTermsAndOffsets()
    {
        var source = WriteSource("s1", new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["body\0alpha"] = [0, 2],
            ["body\0beta"] = [1]
        }, new Dictionary<int, int>
        {
            [0] = 10,
            [1] = 11,
            [2] = 12
        });
        var outPos = Path.Combine(_dir, "merged.pos");
        var outDic = Path.Combine(_dir, "merged.dic");

        StreamingPostingsMerger.Merge([source], outPos, outDic);

        Assert.Equal(["body\0alpha", "body\0beta"], ReadTerms(outDic));
        Assert.Equal([10, 12], ReadDocIds(outDic, outPos, "body\0alpha"));
        Assert.Equal([11], ReadDocIds(outDic, outPos, "body\0beta"));
    }

    [Fact(DisplayName = "StreamingPostingsMerger: Returns The Buffers It Rents For Each Term")]
    public void Merge_ManyTerms_ReturnsRentedBuffers()
    {
        const int terms = 5_000;
        var docs = new Dictionary<int, int> { [0] = 0 };
        var source = WriteSource("s1", Enumerable.Range(0, terms)
            .ToDictionary(static term => $"body\0{term:D5}", static _ => new[] { 0 }, StringComparer.Ordinal), docs);

        long before = GC.GetAllocatedBytesForCurrentThread();
        StreamingPostingsMerger.Merge([source], Path.Combine(_dir, "merged.pos"), Path.Combine(_dir, "merged.dic"));
        long perTerm = (GC.GetAllocatedBytesForCurrentThread() - before) / terms;

        Assert.True(perTerm <= 1_700, $"Merging allocated {perTerm} bytes for each term.");
    }

    [Fact(DisplayName = "StreamingPostingsMerger: Two Sources Remap And Sort Terms")]
    public void Merge_TwoSources_RemapAndSortTerms()
    {
        var source1 = WriteSource("s1", new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["body\0alpha"] = [0, 1],
            ["body\0gamma"] = [2]
        }, new Dictionary<int, int>
        {
            [0] = 0,
            [1] = 2,
            [2] = 3
        });
        var source2 = WriteSource("s2", new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["body\0alpha"] = [0],
            ["body\0beta"] = [1]
        }, new Dictionary<int, int>
        {
            [0] = 4,
            [1] = 5
        });
        var outPos = Path.Combine(_dir, "merged_two.pos");
        var outDic = Path.Combine(_dir, "merged_two.dic");

        StreamingPostingsMerger.Merge([source1, source2], outPos, outDic);

        Assert.Equal(["body\0alpha", "body\0beta", "body\0gamma"], ReadTerms(outDic));
        Assert.Equal([0, 2, 4], ReadDocIds(outDic, outPos, "body\0alpha"));
        Assert.Equal([5], ReadDocIds(outDic, outPos, "body\0beta"));
        Assert.Equal([3], ReadDocIds(outDic, outPos, "body\0gamma"));
    }

    [Fact(DisplayName = "StreamingPostingsMerger: Drops Unmapped Docs And Empty Terms")]
    public void Merge_DropsUnmappedDocsAndEmptyTerms()
    {
        var source = WriteSource("s1", new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["body\0kept"] = [0, 1],
            ["body\0dropped"] = [2]
        }, new Dictionary<int, int>
        {
            [1] = 7
        });
        var outPos = Path.Combine(_dir, "merged_drop.pos");
        var outDic = Path.Combine(_dir, "merged_drop.dic");

        StreamingPostingsMerger.Merge([source], outPos, outDic);

        Assert.Equal(["body\0kept"], ReadTerms(outDic));
        Assert.Equal([7], ReadDocIds(outDic, outPos, "body\0kept"));
        Assert.Empty(ReadDocIds(outDic, outPos, "body\0dropped"));
    }

    private StreamingPostingsMerger.Source WriteSource(
        string name,
        Dictionary<string, int[]> postings,
        IReadOnlyDictionary<int, int> docIdMap,
        IReadOnlyDictionary<string, float[]>? fieldNorms = null)
    {
        var posPath = Path.Combine(_dir, name + ".pos");
        var dicPath = Path.Combine(_dir, name + ".dic");
        var nrmPath = Path.Combine(_dir, name + ".nrm");
        int docCount = fieldNorms?.Values.FirstOrDefault()?.Length ?? 0;
        NormsWriter.Write(nrmPath, fieldNorms ?? new Dictionary<string, float[]>(), docCount: docCount);
        var offsets = new Dictionary<string, long>(StringComparer.Ordinal);
        var terms = postings.Keys.OrderBy(term => term, StringComparer.Ordinal).ToList();

        // Write current postings through the shared term encoder.
        using (var posOutput = new IndexOutput(posPath))
        {
            using var _scope = CodecFileHeader.BeginStreamingWrite(posOutput, CodecConstants.PostingsVersion);

            var encoder = new PostingsTermEncoder(posOutput);
            foreach (var term in terms)
            {
                encoder.StartTerm(hasFreqs: true, hasPositions: false, hasPayloads: false);
                foreach (int docId in postings[term].OrderBy(docId => docId))
                    encoder.AddPosting(docId, 1, 0, positionCount: 0);

                offsets[term] = encoder.FinishTerm();
            }
        }

        TermDictionaryWriter.Write(dicPath, terms, offsets);
        int maxOldId = -1;
        foreach (var k in docIdMap.Keys) if (k > maxOldId) maxOldId = k;
        var docMapArr = new int[maxOldId + 1];
        for (int i = 0; i < docMapArr.Length; i++) docMapArr[i] = -1;
        foreach (var kv in docIdMap) docMapArr[kv.Key] = kv.Value;
        string basePath = Path.Combine(_dir, name);
        return new StreamingPostingsMerger.Source
        {
            OpenInput = extension => new IndexInput(basePath + extension),
            DocIdMap = docMapArr
        };
    }

    [Fact(DisplayName = "StreamingPostingsMerger: Preserves per-document norms in skip entries")]
    public void Merge_PreservesNormsInSkipEntries()
    {
        // 130 docs creates one full 128-doc block plus a tail, so one skip entry is emitted.
        var docIds = Enumerable.Range(0, 130).ToArray();
        var norms = new byte[130];
        Array.Fill(norms, (byte)50);
        norms[0] = 200;

        var fieldNorms = new Dictionary<string, float[]>(StringComparer.Ordinal)
        {
            ["body"] = norms.Select(n => n / 255f).ToArray()
        };
        var postings = new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["body\0term"] = docIds
        };
        var source = WriteSource("norms", postings, docIds.ToDictionary(id => id), fieldNorms);

        var outPos = Path.Combine(_dir, "merged_norms.pos");
        var outDic = Path.Combine(_dir, "merged_norms.dic");
        StreamingPostingsMerger.Merge([source], outPos, outDic);

        Assert.Equal(["body\0term"], ReadTerms(outDic));

        using var input = new IndexInput(outPos);
        _ = PostingsEnum.ValidateFileHeader(input);
        using var dic = TermDictionaryReader.Open(outDic);
        long offset = dic.EnumerateAllTerms().Single(t => t.Term == "body\0term").Offset;

        var enumv = BlockPostingsEnum.Create(input, PostingsTermMetadata.Read(input, offset));
        Assert.Equal(1, enumv.SkipEntries.Length);
        Assert.Equal((byte)200, enumv.SkipEntries[0].MaxNormInBlock);
    }
    [Theory(DisplayName = "StreamingPostingsMerger: Deleted postings drop their positions")]
    [InlineData(false)]
    [InlineData(true)]
    public void Merge_DeletedPosting_DropsItsPositions(bool explicitCounts)
    {
        // Explicit counts arise when a document's position count differs from its frequency.
        int middleFreq = explicitCounts ? 3 : 2;
        var source = WritePositionalSource("pos_deleted", "body\0term", hasPayloads: false,
        [
            (0, 1, [4], null),
            (1, middleFreq, [7, 9], null),
            (2, 2, [1, 5], null),
        ], deletedDocId: 1);

        var outPos = Path.Combine(_dir, "merged_pos_deleted.pos");
        var outDic = Path.Combine(_dir, "merged_pos_deleted.dic");
        StreamingPostingsMerger.Merge([source], outPos, outDic);

        var postings = ReadPositions(outDic, outPos, "body\0term");
        Assert.Equal([(0, 1, "4", ""), (1, 2, "1,5", "")], postings);
    }

    [Fact(DisplayName = "StreamingPostingsMerger: Mixed position and payload sources stay aligned")]
    public void Merge_MixedPositionAndPayloadSources_StayAligned()
    {
        var withPayloads = WritePositionalSource("pos_payloads", "body\0term", hasPayloads: true,
        [
            (0, 2, [1, 3], [[0xAA], []]),
            (1, 1, [2], [[0xBB, 0xCC]]),
        ]);
        var plain = WritePositionalSource("pos_plain", "body\0term", hasPayloads: false,
        [
            (0, 1, [6], null),
        ], docIdOffset: 2);
        var docsOnly = WritePositionalSource("pos_docs_only", "body\0term", hasPayloads: false,
        [
            (0, 1, null, null),
        ], docIdOffset: 3);

        var outPos = Path.Combine(_dir, "merged_mixed.pos");
        var outDic = Path.Combine(_dir, "merged_mixed.dic");
        StreamingPostingsMerger.Merge([withPayloads, plain, docsOnly], outPos, outDic);

        var postings = ReadPositions(outDic, outPos, "body\0term");
        Assert.Equal(
            [(0, 2, "1,3", "AA|"), (1, 1, "2", "BBCC"), (2, 1, "6", ""), (3, 1, "", "")],
            postings);
    }

    /// <summary>
    /// Writes one positional term through the shared encoder. A null position array writes a
    /// term without positions. Doc IDs map to <c>docIdOffset + id</c>, except <paramref name="deletedDocId"/>.
    /// </summary>
    private StreamingPostingsMerger.Source WritePositionalSource(
        string name,
        string term,
        bool hasPayloads,
        (int DocId, int Freq, int[]? Positions, byte[][]? Payloads)[] postings,
        int deletedDocId = -1,
        int docIdOffset = 0)
    {
        var posPath = Path.Combine(_dir, name + ".pos");
        var dicPath = Path.Combine(_dir, name + ".dic");
        NormsWriter.Write(Path.Combine(_dir, name + ".nrm"), new Dictionary<string, float[]>(), docCount: 0);
        bool hasPositions = postings.All(posting => posting.Positions is not null);
        long offset;
        using (var posOutput = new IndexOutput(posPath))
        {
            using var _scope = CodecFileHeader.BeginStreamingWrite(posOutput, CodecConstants.PostingsVersion);
            var encoder = new PostingsTermEncoder(posOutput);
            encoder.StartTerm(hasFreqs: true, hasPositions, hasPayloads);
            foreach (var posting in postings)
                encoder.AddPosting(posting.DocId, posting.Freq, 0, posting.Positions?.Length ?? 0);
            encoder.FinishDocuments();
            if (hasPositions)
            {
                foreach (var posting in postings)
                    encoder.WritePositions(posting.Positions, posting.Payloads ?? []);
            }

            offset = encoder.FinishTerm();
        }

        TermDictionaryWriter.Write(dicPath, [term], new Dictionary<string, long> { [term] = offset });
        var docMap = new int[postings.Max(posting => posting.DocId) + 1];
        for (int i = 0; i < docMap.Length; i++)
            docMap[i] = i == deletedDocId ? -1 : docIdOffset + i - (deletedDocId >= 0 && i > deletedDocId ? 1 : 0);
        string basePath = Path.Combine(_dir, name);
        return new StreamingPostingsMerger.Source
        {
            OpenInput = extension => new IndexInput(basePath + extension),
            DocIdMap = docMap
        };
    }

    private static List<(int DocId, int Freq, string Positions, string Payloads)> ReadPositions(
        string dicPath, string posPath, string term)
    {
        using var dic = TermDictionaryReader.Open(dicPath);
        Assert.True(dic.TryGetPostingsOffset(term, out long offset));
        using var input = new IndexInput(posPath);
        _ = PostingsEnum.ValidateFileHeader(input);
        using var postings = PostingsEnum.CreateWithPositions(input, offset);
        var rows = new List<(int, int, string, string)>();
        while (postings.MoveNext())
        {
            var positions = postings.GetCurrentPositions().ToArray();
            var payloads = Enumerable.Range(0, positions.Length)
                .Select(i => Convert.ToHexString(postings.GetPayload(i))).ToArray();
            rows.Add((postings.DocId, postings.Freq, string.Join(',', positions),
                payloads.All(string.IsNullOrEmpty) ? "" : string.Join('|', payloads)));
        }

        return rows;
    }

    private static string[] ReadTerms(string dicPath)
    {
        using var dic = TermDictionaryReader.Open(dicPath);
        return [.. dic.EnumerateAllTerms().Select(static entry => entry.Term)];
    }

    private static int[] ReadDocIds(string dicPath, string posPath, string term)
    {
        using var dic = TermDictionaryReader.Open(dicPath);
        if (!dic.TryGetPostingsOffset(term, out long offset))
            return [];

        using var input = new IndexInput(posPath);
        var postings = PostingsEnum.Create(input, offset);
        try
        {
            var docIds = new List<int>();
            while (postings.MoveNext())
                docIds.Add(postings.DocId);
            return [.. docIds];
        }
        finally
        {
            postings.Dispose();
        }
    }
}
