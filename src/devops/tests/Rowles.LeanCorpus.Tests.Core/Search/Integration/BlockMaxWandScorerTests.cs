using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;

[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class BlockMaxWandScorerTests
{
    private static void AssertEquivalentResults(TopDocs expected, TopDocs actual)
    {
        Assert.Equal(expected.TotalHits, actual.TotalHits);
        Assert.Equal(expected.ScoreDocs.Length, actual.ScoreDocs.Length);

        for (int i = 0; i < expected.ScoreDocs.Length; i++)
        {
            Assert.Equal(expected.ScoreDocs[i].DocId, actual.ScoreDocs[i].DocId);
            Assert.Equal(expected.ScoreDocs[i].Score, actual.ScoreDocs[i].Score, precision: 4);
        }
    }

    [Fact(DisplayName = "Score: Single Term Returns All Docs")]
    public void Score_SingleTerm_ReturnsAllDocs()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var docPath = Path.Combine(dir, "single.doc");
            int[] docIds = [10, 20, 30, 40, 50];
            int[] freqs = [1, 2, 3, 2, 1];

            TermPostingMetadata meta;
            using (var docOut = new IndexOutput(docPath))
            {
                using var writer = new BlockPostingsWriter(docOut);
                writer.StartTerm();
                for (int i = 0; i < docIds.Length; i++)
                    writer.AddPosting(docIds[i], freqs[i]);
                meta = writer.FinishTerm();
            }

            using var input = new IndexInput(docPath);
            var postings = BlockPostingsEnum.Create(
                input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

            var termScorer = new BlockMaxWandScorer.TermScorer(
                postings, idf: 1.0f, k1: 1.2f, b: 0.75f, avgDl: 100f);

            var wand = new BlockMaxWandScorer([termScorer]);
            var results = wand.Score(topN: 10);

            Assert.Equal(docIds.Length, results.ScoreDocs.Length);
            var returned = results.ScoreDocs.Select(r => r.DocId).OrderBy(id => id).ToArray();
            Assert.Equal(docIds, returned);
            Assert.All(results.ScoreDocs, r => Assert.True(r.Score > 0f));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "WAND: Documents with only a common term are passed over once they cannot reach the top")]
    public void CommonTermAlone_IsNotScored()
    {
        // The rare term is in every stretch of 128 documents, so the limits of the blocks never rule out a whole stretch.
        int[] common = [.. Enumerable.Range(0, 20_000)];
        int[] rare = [.. Enumerable.Range(0, 200).Select(static i => i * 100)];
        using var lists = new PostingLists((common, [.. common.Select(static _ => 1)]), (rare, [.. rare.Select(static i => i % 7 + 1)]));

        var wand = new BlockMaxWandScorer(lists.Scorers(0.1f, 5f));
        var found = wand.Score(topN: 5);

        AssertSame(lists.ScoreAll(5, 0.1f, 5f), found);
        Assert.InRange(wand.DocumentsScored, 5, 1_000);
    }

    [Fact(DisplayName = "WAND: Blocks whose highest score cannot reach the top are passed over as a whole")]
    public void WeakBlocks_AreSkipped()
    {
        int[] documents = [.. Enumerable.Range(0, 20_000)];
        using var lists = new PostingLists((documents, [.. documents.Select(static i => i is < 5 or 12_345 ? 9 : 1)]));

        var wand = new BlockMaxWandScorer(lists.Scorers(1f));
        var found = wand.Score(topN: 6);

        AssertSame(lists.ScoreAll(6, 1f), found);
        // The sixth of the best is far on, so everything before it is scored, and nothing after its block.
        Assert.InRange(wand.DocumentsScored, 12_346, 12_346 + 128);
        Assert.InRange(wand.BlocksSkipped, 1, 20_000 / 128);
    }

    [Fact(DisplayName = "WAND: A limit leaves room for the rounding of the scores")]
    public void Limit_LeavesRoomForRounding()
    {
        var random = new Random(4117); // NOSONAR: S2245, repeatable test data.
        int roundedUp = 0;
        for (int round = 0; round < 20_000; round++)
        {
            float[] scores = [.. Enumerable.Range(0, random.Next(2, 30)).Select(_ => random.NextSingle() * random.Next(1, 20))];
            float sum = 0f;
            foreach (float score in scores)
                sum += score;
            double limit = scores.Sum(static score => (double)score);
            roundedUp += sum > limit ? 1 : 0;
            Assert.False(BlockMaxWandScorer.CannotExceed(limit, MathF.BitDecrement(sum)), $"{sum:R} with a limit of {limit:R}");
        }

        Assert.True(roundedUp > 1_000, $"Only {roundedUp} sums were rounded up.");
        Assert.True(BlockMaxWandScorer.CannotExceed(1.0, 1.001f));
        Assert.False(BlockMaxWandScorer.CannotExceed(1.0, float.NegativeInfinity));
    }

    [Fact(DisplayName = "WAND: Random term lists give exactly the documents and scores of scoring everything")]
    public void RandomLists_MatchScoringEverything()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
            var terms = Enumerable.Range(0, random.Next(1, 9)).Select(_ =>
            {
                double share = Math.Pow(10, -3 * random.NextDouble());
                int[] documents = [.. Enumerable.Range(0, 4_000).Where(_ => random.NextDouble() < share)];
                // Few different frequencies and weights give many equal scores.
                return (Documents: documents, Frequencies: documents.Select(_ => random.Next(12) == 0 ? random.Next(1, 40) : 1).ToArray());
            }).Where(static term => term.Documents.Length > 0).ToArray();
            float[] weights = [.. terms.Select(_ => random.Next(-1, 6) / 3f)];
            using var lists = new PostingLists(terms);

            foreach (int top in new[] { 1, 10, 500 })
                AssertSame(lists.ScoreAll(top, weights), new BlockMaxWandScorer(lists.Scorers(weights)).Score(top));
        }
    }

    private static void AssertSame(TopDocs expected, TopDocs actual)
        => Assert.Equal(expected.ScoreDocs.ToArray().Select(static hit => (hit.DocId, hit.Score)), actual.ScoreDocs.ToArray().Select(static hit => (hit.DocId, hit.Score)));

    /// <summary>The postings of a few terms in a file.</summary>
    private sealed class PostingLists : IDisposable
    {
        private readonly string _folder = RepositoryTemporaryStorage.NewPath("tests");
        private readonly TermPostingMetadata[] _terms;
        private readonly IndexInput _input;

        public PostingLists(params (int[] Documents, int[] Frequencies)[] terms)
        {
            Directory.CreateDirectory(_folder);
            string path = Path.Combine(_folder, "lists.doc");
            using (var output = new IndexOutput(path))
            {
                _terms = [.. terms.Select(term =>
                {
                    using var writer = new BlockPostingsWriter(output);
                    writer.StartTerm();
                    for (int i = 0; i < term.Documents.Length; i++)
                        writer.AddPosting(term.Documents[i], term.Frequencies[i]);
                    return writer.FinishTerm();
                })];
            }

            _input = new IndexInput(path);
        }

        public BlockMaxWandScorer.TermScorer[] Scorers(params float[] weights)
            => [.. _terms.Zip(weights, (term, weight) => new BlockMaxWandScorer.TermScorer(
                BlockPostingsEnum.Create(_input, term.DocStartOffset, term.SkipOffset, term.DocFreq), weight, 1.2f, 0.75f, 50f))];

        public TopDocs ScoreAll(int top, params float[] weights)
        {
            var scores = new SortedDictionary<int, float>();
            foreach (var scorer in Scorers(weights))
            {
                while (scorer.Postings.NextDoc() is var document and not BlockPostingsEnum.NoMoreDocs)
                    scores[document] = scores.GetValueOrDefault(document) + scorer.ScoreCurrent();
            }

            var collector = new TopNCollector(top);
            foreach (var (document, score) in scores)
                collector.Collect(document, score);
            return collector.ToTopDocs();
        }

        public void Dispose()
        {
            _input.Dispose();
            Directory.Delete(_folder, true);
        }
    }

    [Fact(DisplayName = "WAND: Top-K Matches Brute Force")]
    public void Wand_TopKMatchesBruteForce()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var docPathA = Path.Combine(dir, "a.doc");
            var docPathB = Path.Combine(dir, "b.doc");

            TermPostingMetadata metaA, metaB;
            using (var docOutA = new IndexOutput(docPathA))
            {
                using var writer = new BlockPostingsWriter(docOutA);
                writer.StartTerm();
                for (int i = 0; i < 200; i += 2) writer.AddPosting(i, freq: 2);
                metaA = writer.FinishTerm();
            }
            using (var docOutB = new IndexOutput(docPathB))
            {
                using var writer = new BlockPostingsWriter(docOutB);
                writer.StartTerm();
                for (int i = 0; i < 200; i++) writer.AddPosting(i, freq: 1);
                metaB = writer.FinishTerm();
            }

            using var inputA = new IndexInput(docPathA);
            using var inputB = new IndexInput(docPathB);
            var pa = BlockPostingsEnum.Create(inputA, metaA.DocStartOffset, metaA.SkipOffset, metaA.DocFreq);
            var pb = BlockPostingsEnum.Create(inputB, metaB.DocStartOffset, metaB.SkipOffset, metaB.DocFreq);

            var scorers = new[]
            {
                new BlockMaxWandScorer.TermScorer(pa, idf: 1.5f, k1: 1.2f, b: 0.75f, avgDl: 50f),
                new BlockMaxWandScorer.TermScorer(pb, idf: 1.0f, k1: 1.2f, b: 0.75f, avgDl: 50f),
            };
            var wand = new BlockMaxWandScorer(scorers);
            var wandResults = wand.Score(topN: 10);

            using var inputA2 = new IndexInput(docPathA);
            using var inputB2 = new IndexInput(docPathB);
            var pa2 = BlockPostingsEnum.Create(inputA2, metaA.DocStartOffset, metaA.SkipOffset, metaA.DocFreq);
            var pb2 = BlockPostingsEnum.Create(inputB2, metaB.DocStartOffset, metaB.SkipOffset, metaB.DocFreq);

            var bf = new TopNCollector(10);
            int curA = pa2.NextDoc(), curB = pb2.NextDoc();
            while (true)
            {
                int minDoc = Math.Min(curA, curB);
                if (minDoc == BlockPostingsEnum.NoMoreDocs) break;
                float score = 0f;
                if (curA == minDoc)
                {
                    float tf = pa2.Freq;
                    score += 1.5f * ((tf * 2.2f) / (tf + 1.2f * (0.25f + 0.75f * (50f / 50f))));
                    curA = pa2.NextDoc();
                }
                if (curB == minDoc)
                {
                    float tf = pb2.Freq;
                    score += 1.0f * ((tf * 2.2f) / (tf + 1.2f * (0.25f + 0.75f * (50f / 50f))));
                    curB = pb2.NextDoc();
                }
                bf.Collect(minDoc, score);
            }
            var bfResults = bf.ToTopDocs();

            Assert.Equal(bfResults.ScoreDocs.Length, wandResults.ScoreDocs.Length);
            for (int i = 0; i < bfResults.ScoreDocs.Length; i++)
            {
                Assert.Equal(bfResults.ScoreDocs[i].DocId, wandResults.ScoreDocs[i].DocId);
                Assert.Equal(bfResults.ScoreDocs[i].Score, wandResults.ScoreDocs[i].Score, 4);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "WAND: Small posting list does not skip valid tail docs")]
    public void Wand_SmallPostingList_DoesNotSkipValidTailDocs()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var docPath = Path.Combine(dir, "small.doc");
            TermPostingMetadata meta;
            using (var docOut = new IndexOutput(docPath))
            {
                using var writer = new BlockPostingsWriter(docOut);
                writer.StartTerm();
                // 5 docs in a single block; topN=2 means the collector fills before
                // the block is finished, so WAND must bound the remaining docs safely.
                for (int i = 0; i < 5; i++) writer.AddPosting(i, freq: i + 1);
                meta = writer.FinishTerm();
            }

            using var input = new IndexInput(docPath);
            var postings = BlockPostingsEnum.Create(
                input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

            var termScorer = new BlockMaxWandScorer.TermScorer(
                postings, idf: 1.0f, k1: 1.2f, b: 0.75f, avgDl: 100f);

            var wand = new BlockMaxWandScorer([termScorer]);
            var results = wand.Score(topN: 2);

            Assert.Equal(2, results.ScoreDocs.Length);
            // Highest-scoring docs are those with highest frequency: doc 4 (freq 5) and doc 3 (freq 4).
            Assert.Equal(4, results.ScoreDocs[0].DocId);
            Assert.Equal(3, results.ScoreDocs[1].DocId);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "WAND: Tail block after full blocks is bounded safely")]
    public void Wand_TailBlockAfterFullBlocks_IsBoundedSafely()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var docPathA = Path.Combine(dir, "a.doc");
            var docPathB = Path.Combine(dir, "b.doc");

            // Term A: 140 docs, last 12 form a tail block. The tail contains doc 139 with freq 50.
            TermPostingMetadata metaA, metaB;
            using (var docOutA = new IndexOutput(docPathA))
            {
                using var writer = new BlockPostingsWriter(docOutA);
                writer.StartTerm();
                for (int i = 0; i < 140; i++) writer.AddPosting(i, freq: i == 139 ? 50 : 1);
                metaA = writer.FinishTerm();
            }
            // Term B: 140 docs, all freq 1.
            using (var docOutB = new IndexOutput(docPathB))
            {
                using var writer = new BlockPostingsWriter(docOutB);
                writer.StartTerm();
                for (int i = 0; i < 140; i++) writer.AddPosting(i, freq: 1);
                metaB = writer.FinishTerm();
            }

            using var inputA = new IndexInput(docPathA);
            using var inputB = new IndexInput(docPathB);
            var pa = BlockPostingsEnum.Create(inputA, metaA.DocStartOffset, metaA.SkipOffset, metaA.DocFreq);
            var pb = BlockPostingsEnum.Create(inputB, metaB.DocStartOffset, metaB.SkipOffset, metaB.DocFreq);

            var scorers = new[]
            {
                new BlockMaxWandScorer.TermScorer(pa, idf: 1.5f, k1: 1.2f, b: 0.75f, avgDl: 100f),
                new BlockMaxWandScorer.TermScorer(pb, idf: 1.0f, k1: 1.2f, b: 0.75f, avgDl: 100f),
            };
            var wand = new BlockMaxWandScorer(scorers);
            var results = wand.Score(topN: 5);

            // Doc 139 has a very high score because term A has freq 50 there.
            // The others all score the same, and the first of them take the places left.
            Assert.Equal([139, 0, 1, 2, 3], results.ScoreDocs.Select(static hit => hit.DocId));
            float high = Score(50, 1.5f) + Score(1, 1f), low = Score(1, 1.5f) + Score(1, 1f);
            Assert.All(results.ScoreDocs, hit => Assert.Equal(hit.DocId == 139 ? high : low, hit.Score, 4));

            // Without lengths every document counts as long as the average.
            static float Score(int frequency, float idf) => idf * frequency * 2.2f / (frequency + 1.2f);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "Flush: per-document norms are written into posting skip entries")]
    public void Flush_WritesNormsIntoSkipEntries()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            using var mmap = new MMapDirectory(dir);
            var config = new IndexWriterConfig
            {
                MaxBufferedDocs = 1000,
                MergePolicy = NoMergePolicy.Instance
            };
            using var writer = new IndexWriter(mmap, config);

            // 300 docs containing the same term with varying lengths, so norms vary.
            for (int i = 0; i < 300; i++)
            {
                var doc = new LeanDocument();
                // The shortest document of each block has 6, 3 and 1 words.
                int repeats = (i < 128 ? 6 : i < 256 ? 3 : 1) + (i % 10);
                doc.Add(new TextField("body", string.Join(" ", Enumerable.Repeat("term", repeats))));
                writer.AddDocument(doc);
            }
            writer.Commit();

            var segPos = Directory.GetFiles(dir, "seg_*.pos").Single();
            var segDic = segPos.Replace(".pos", ".dic");

            using var input = new IndexInput(segPos);
            _ = PostingsEnum.ValidateFileHeader(input);
            using var dictionary = TermDictionaryReader.Open(segDic);
            var termEntry = dictionary.EnumerateAllTerms().Single(t => t.Term == "body\0term");

            input.Seek(termEntry.Offset);
            long docStart = input.ReadInt64();
            int docFreq = input.ReadInt32();
            long skipOffset = input.ReadInt64();
            input.ReadBoolean(); // hasFreqs
            input.ReadBoolean(); // hasPositions
            input.ReadBoolean(); // hasPayloads
            var postings = BlockPostingsEnum.Create(input, docStart, skipOffset, docFreq);
            Assert.True(postings.SkipEntries.Length > 0, "Expected at least one skip entry for 300 docs.");
            Assert.Equal(
                new[] { 6, 3, 1 }.Take(postings.SkipEntries.Length).Select(static length => Rowles.LeanCorpus.Codecs.DocValues.NormsWriter.QuantiseNorm(1f / (1 + length))),
                postings.SkipEntries.ToArray().Select(static skip => skip.MaxNormInBlock));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "WAND: real norms produce lower block-max scores than the zero-norm fallback")]
    public void Wand_RealNorms_LowerBlockMaxScores()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var docPathWith = Path.Combine(dir, "with.doc");
            var docPathWithout = Path.Combine(dir, "without.doc");

            TermPostingMetadata metaWithNorms, metaWithoutNorms;
            using (var docOut = new IndexOutput(docPathWith))
            {
                using var writer = new BlockPostingsWriter(docOut);
                writer.StartTerm();
                for (int i = 0; i < 300; i++)
                    writer.AddPosting(i, (i % 5) + 1, norm: (byte)((i < 128 ? 20 : 60) + (i % 10)));
                metaWithNorms = writer.FinishTerm();
            }
            using (var docOut = new IndexOutput(docPathWithout))
            {
                using var writer = new BlockPostingsWriter(docOut);
                writer.StartTerm();
                for (int i = 0; i < 300; i++)
                    writer.AddPosting(i, (i % 5) + 1);
                metaWithoutNorms = writer.FinishTerm();
            }

            using var inputWith = new IndexInput(docPathWith);
            using var inputWithout = new IndexInput(docPathWithout);
            var postingsWith = BlockPostingsEnum.Create(inputWith, metaWithNorms.DocStartOffset, metaWithNorms.SkipOffset, metaWithNorms.DocFreq);
            var postingsWithout = BlockPostingsEnum.Create(inputWithout, metaWithoutNorms.DocStartOffset, metaWithoutNorms.SkipOffset, metaWithoutNorms.DocFreq);

            var scorerWith = new BlockMaxWandScorer.TermScorer(postingsWith, idf: 2.5f, k1: 1.2f, b: 0.75f, avgDl: 100f);
            var scorerWithout = new BlockMaxWandScorer.TermScorer(postingsWithout, idf: 2.5f, k1: 1.2f, b: 0.75f, avgDl: 100f);

            Assert.True(scorerWith.BlockMaxScores.Length > 0);
            for (int i = 0; i < scorerWith.BlockMaxScores.Length; i++)
            {
                Assert.True(scorerWith.BlockMaxScores[i] < scorerWithout.BlockMaxScores[i],
                    $"Block {i}: real norms should yield a tighter bound than the zero-norm fallback.");
            }
            // The highest norms are 29 and 69, which are at least 7 and 2 words long, and the highest frequency is 5.
            Assert.Equal([Bound(7), Bound(2)], scorerWith.BlockMaxScores.Take(2).Select(static bound => MathF.Round(bound, 4)));

            static float Bound(int length) => MathF.Round(2.5f * 5 * 2.2f / (5 + 1.2f * (0.25f + 0.75f * length / 100f)), 4);
        }
        finally { Directory.Delete(dir, true); }
    }


    #region Absent-term segment-local tests for repaired WAND

    private static LeanDocument Doc(string body)
    {
        var d = new LeanDocument();
        d.Add(new TextField("body", body));
        return d;
    }

    [Fact(DisplayName = "WAND: absent Should term from one segment does not crash")]
    public void Wand_AbsentShouldTerm_DoesNotCrash()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var storeDir = new MMapDirectory(dir);

            // Segment 0: has both "alpha" and "beta"
            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MaxBufferedDocs = 2 }))
            {
                writer.AddDocument(Doc("alpha beta"));
                writer.AddDocument(Doc("alpha"));
                writer.Commit();
            }

            // Segment 1: only "beta" (alpha absent from this segment)
            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MaxBufferedDocs = 2 }))
            {
                writer.AddDocument(Doc("beta gamma"));
                writer.Commit();
            }

            var q = new BooleanQuery.Builder()
                .Add(new TermQuery("body", "alpha"), Occur.Should)
                .Add(new TermQuery("body", "beta"), Occur.Should)
                .Build();

            using var searcherWand = new IndexSearcher(storeDir, new IndexSearcherConfig { EnableBlockMaxWand = true });
            using var searcherScalar = new IndexSearcher(storeDir);

            var wandResults = searcherWand.Search(q, 2, TestContext.Current.CancellationToken);
            var scalarResults = searcherScalar.Search(q, 2, TestContext.Current.CancellationToken);

            AssertEquivalentResults(scalarResults, wandResults);
            Assert.Equal(3, wandResults.TotalHits);
            Assert.True(searcherWand.BlockMaxWandSegmentSearches > 0, "The block-max route did not run.");
            Assert.Equal(0, searcherScalar.BlockMaxWandSegmentSearches);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "WAND: absent Must term causes zero matches from that segment")]
    public void Wand_AbsentMustTerm_ReturnsZeroFromSegment()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var storeDir = new MMapDirectory(dir);

            // Segment 0: alpha present
            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MaxBufferedDocs = 2 }))
            {
                writer.AddDocument(Doc("alpha beta"));
                writer.Commit();
            }

            // Segment 1: alpha absent, only beta
            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MaxBufferedDocs = 2 }))
            {
                writer.AddDocument(Doc("beta gamma"));
                writer.Commit();
            }

            var q = new BooleanQuery.Builder()
                .Add(new TermQuery("body", "alpha"), Occur.Must)
                .Add(new TermQuery("body", "beta"), Occur.Should)
                .Build();

            using var searcherWand = new IndexSearcher(storeDir, new IndexSearcherConfig { EnableBlockMaxWand = true });
            using var searcherScalar = new IndexSearcher(storeDir);

            var wandResults = searcherWand.Search(q, 10, TestContext.Current.CancellationToken);
            var scalarResults = searcherScalar.Search(q, 10, TestContext.Current.CancellationToken);

            AssertEquivalentResults(scalarResults, wandResults);
            Assert.Equal(1, wandResults.TotalHits);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "WAND: absent MustNot term is harmless")]
    public void Wand_AbsentMustNot_IsHarmless()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var storeDir = new MMapDirectory(dir);

            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MaxBufferedDocs = 10 }))
            {
                writer.AddDocument(Doc("alpha beta"));
                writer.AddDocument(Doc("alpha gamma"));
                writer.Commit();
            }

            var qNoMustNot = new BooleanQuery.Builder()
                .Add(new TermQuery("body", "alpha"), Occur.Should)
                .Build();
            var qWithMustNot = new BooleanQuery.Builder()
                .Add(new TermQuery("body", "alpha"), Occur.Should)
                .Add(new TermQuery("body", "nonexistent"), Occur.MustNot)
                .Build();

            using var searcherWand = new IndexSearcher(storeDir, new IndexSearcherConfig { EnableBlockMaxWand = true });
            using var searcherScalar = new IndexSearcher(storeDir);

            var wandNoMN = searcherWand.Search(qNoMustNot, 10, TestContext.Current.CancellationToken);
            var wandWithMN = searcherWand.Search(qWithMustNot, 10, TestContext.Current.CancellationToken);
            var scalarWithMN = searcherScalar.Search(qWithMustNot, 10, TestContext.Current.CancellationToken);

            Assert.Equal(2, wandNoMN.TotalHits);
            Assert.Equal(2, wandWithMN.TotalHits);
            AssertEquivalentResults(scalarWithMN, wandWithMN);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "WAND: all Should terms absent from one segment returns safely")]
    public void Wand_AllShouldTermsAbsentFromSegment_ReturnsSafely()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var storeDir = new MMapDirectory(dir);

            // Segment 0: has "alpha"
            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MaxBufferedDocs = 2 }))
            {
                writer.AddDocument(Doc("alpha"));
                writer.Commit();
            }

            // Segment 1: only "gamma" (neither alpha nor beta present)
            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MaxBufferedDocs = 2 }))
            {
                writer.AddDocument(Doc("gamma"));
                writer.Commit();
            }

            var q = new BooleanQuery.Builder()
                .Add(new TermQuery("body", "alpha"), Occur.Should)
                .Add(new TermQuery("body", "beta"), Occur.Should)
                .Build();

            using var searcherWand = new IndexSearcher(storeDir, new IndexSearcherConfig { EnableBlockMaxWand = true });
            using var searcherScalar = new IndexSearcher(storeDir);

            var wandResults = searcherWand.Search(q, 10, TestContext.Current.CancellationToken);
            var scalarResults = searcherScalar.Search(q, 10, TestContext.Current.CancellationToken);

            AssertEquivalentResults(scalarResults, wandResults);
            Assert.Equal(1, wandResults.TotalHits);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "WAND: deleted documents handled consistently with scalar")]
    public void Wand_DeletedDocuments_MatchesScalar()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            using var storeDir = new MMapDirectory(dir);
            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance }))
            {
                // Every third document is deleted.
                for (int i = 0; i < 3_000; i++)
                    writer.AddDocument(Doc((i % 2 == 0 ? "alpha" : "beta") + (i % 3 == 0 ? " gamma" : "") + (i % 500 == 1 ? " alpha beta alpha" : "")));
                writer.Commit();
                writer.DeleteDocuments(new TermQuery("body", "gamma"));
                writer.Commit();
            }

            var q = new BooleanQuery.Builder()
                .Add(new TermQuery("body", "alpha"), Occur.Should)
                .Add(new TermQuery("body", "beta"), Occur.Should)
                .Build();
            using var searcherWand = new IndexSearcher(storeDir, new IndexSearcherConfig { EnableBlockMaxWand = true });
            using var searcherScalar = new IndexSearcher(storeDir);

            var wandResults = searcherWand.Search(q, 10, TestContext.Current.CancellationToken);
            var scalarResults = searcherScalar.Search(q, 10, TestContext.Current.CancellationToken);

            Assert.True(searcherWand.BlockMaxWandSegmentSearches > 0, "WAND did not run.");
            Assert.True(searcherWand.BlockMaxWandBlocksSkipped > 0, "WAND skipped nothing.");
            Assert.Equal(0, searcherScalar.BlockMaxWandSegmentSearches);
            AssertEquivalentResults(scalarResults, wandResults);
            Assert.Equal(2_000, wandResults.TotalHits);
            AssertEquivalentResults(scalarResults, searcherWand.Search(q, 10, SearchOptions.Default));
            Assert.Equal(10, wandResults.ScoreDocs.Length);
            Assert.DoesNotContain(wandResults.ScoreDocs, static hit => hit.DocId % 3 == 0);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(DisplayName = "WAND: absent segment-local Should terms preserve competitive top-K results")]
    public void Wand_AbsentShouldTerms_TopKMatchesScalar()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var storeDir = new MMapDirectory(dir);

            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MaxBufferedDocs = 200 }))
            {
                for (int i = 0; i < 150; i++)
                    writer.AddDocument(Doc(string.Join(" ", Enumerable.Repeat("alpha", i + 1))));
                writer.Commit();
            }

            using (var writer = new IndexWriter(storeDir, new IndexWriterConfig { MaxBufferedDocs = 200 }))
            {
                for (int i = 0; i < 150; i++)
                    writer.AddDocument(Doc("beta"));
                writer.Commit();
            }

            var q = new BooleanQuery.Builder()
                .Add(new TermQuery("body", "alpha"), Occur.Should)
                .Add(new TermQuery("body", "beta"), Occur.Should)
                .Build();

            using var searcherWand = new IndexSearcher(storeDir, new IndexSearcherConfig { EnableBlockMaxWand = true });
            using var searcherScalar = new IndexSearcher(storeDir);

            var wandResults = searcherWand.Search(q, 5, TestContext.Current.CancellationToken);
            var scalarResults = searcherScalar.Search(q, 5, TestContext.Current.CancellationToken);

            AssertEquivalentResults(scalarResults, wandResults);
            Assert.True(wandResults.TotalHits > wandResults.ScoreDocs.Length);
        }
        finally { Directory.Delete(dir, true); }
    }

    #endregion
}
