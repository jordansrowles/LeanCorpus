using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Tests for <see cref="IndexStats"/> persistence: write at commit time, load at searcher construction.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexStatsPersistenceTests : IDisposable
{
    private readonly string _dir;

    public IndexStatsPersistenceTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_stats_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    /// <summary>
    /// Verifies the Commit: Writes Stats File scenario.
    /// </summary>
    [Fact(DisplayName = "Commit: Writes Stats File")]
    public void Commit_WritesStatsFile()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            writer.AddDocument(CreateDoc("hello world"));
            writer.Commit();
        }

        var statsPath = IndexStats.GetStatsPath(_dir, 1);
        Assert.True(File.Exists(statsPath), "stats_1.json should exist after commit");
    }

    [Fact(DisplayName = "Persisted Stats: Match Recomputed Stats")]
    public void PersistedStats_MatchRecomputedStats()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            writer.AddDocument(CreateDoc("quick brown fox"));
            writer.AddDocument(CreateDoc("jumped lazy dog twice"));
            writer.AddDocument(CreateDoc("hello"));
            writer.Commit();
        }

        string statsPath = IndexStats.GetStatsPath(_dir, 1);
        AssertStats(Assert.IsType<IndexStats>(IndexStats.TryLoadFrom(statsPath)));

        // Without the file, the searcher has to work the same totals out from the segments.
        File.Delete(statsPath);
        using var searcher = new IndexSearcher(dir);
        AssertStats(searcher.Stats);

        static void AssertStats(IndexStats stats)
        {
            Assert.Equal((3, 3), (stats.TotalDocCount, stats.LiveDocCount));
            Assert.Equal((3, 8L), (stats.GetFieldDocCount("body"), stats.GetFieldLengthSum("body")));
            Assert.Equal(8f / 3f, stats.GetAvgFieldLength("body"), 5);
        }
    }

    /// <summary>
    /// Verifies the Persisted Stats: After Deletion Updates Live Doc Count scenario.
    /// </summary>
    [Fact(DisplayName = "Persisted Stats: After Deletion Updates Live Doc Count")]
    public void PersistedStats_AfterDeletion_UpdatesLiveDocCount()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            writer.AddDocument(CreateDoc("alpha"));
            writer.AddDocument(CreateDoc("beta"));
            writer.AddDocument(CreateDoc("gamma"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "alpha"));
            writer.Commit();
        }

        var stats = IndexStats.TryLoadFrom(IndexStats.GetStatsPath(_dir, 2));
        Assert.NotNull(stats);
        Assert.Equal(3, stats.TotalDocCount);
        Assert.Equal(2, stats.LiveDocCount);
    }

    /// <summary>
    /// Verifies sparse field statistics use the exact live document set for persisted and recomputed stats.
    /// </summary>
    [Fact(DisplayName = "Persisted Stats: Sparse Fields Respect Arbitrary Live Documents")]
    public void PersistedStats_SparseFieldsRespectArbitraryLiveDocuments()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            MaxBufferedDocs = 100,
            MergeThreshold = 100,
        }))
        {
            writer.AddDocument(CreateSparseDoc(bodyText: "alpha beta"));
            writer.AddDocument(CreateSparseDoc(titleText: "middle"));
            writer.AddDocument(CreateSparseDoc(bodyText: "gamma"));
            writer.AddDocument(CreateSparseDoc(titleText: "omega psi"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "alpha"));
            writer.DeleteDocuments(new TermQuery("title", "omega"));
            writer.Commit();
        }

        var statsPath = IndexStats.GetStatsPath(_dir, 2);
        var persisted = IndexStats.TryLoadFrom(statsPath);
        Assert.NotNull(persisted);
        AssertSparseLiveStats(persisted);

        File.Delete(statsPath);
        using var searcher = new IndexSearcher(dir);
        AssertSparseLiveStats(searcher.Stats);
    }

    [Theory(DisplayName = "Statistics: Subtracting Deleted Documents Equals Counting The Rest")]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void Statistics_AfterDeletes_EqualACountOfTheRest(int seed, bool exactLengths)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data, not security.
        using var dir = new MMapDirectory(_dir);
        var config = new IndexWriterConfig
        {
            MaxBufferedDocs = 40,
            MergePolicy = NoMergePolicy.Instance,
            UseCompoundFile = false,
            SoftDeletesEnabled = true,
        };
        int next = 0;
        using (var writer = new IndexWriter(dir, config))
        {
            while (next < 200)
                writer.AddDocument(Make(next++));
            writer.Commit();
        }
        if (!exactLengths)
        {
            foreach (string lengths in Directory.GetFiles(_dir, "*.fln"))
                File.Delete(lengths);
            Foundation.OldIndexFormat.RemoveFileRecords(_dir);
            foreach (string segment in Directory.GetFiles(_dir, "seg_*.stats.json"))
                File.Delete(segment);
        }

        var checkedFiles = new HashSet<string>();
        var softDeleted = new Queue<string>();
        using (var writer = new IndexWriter(dir, config))
        {
            for (int round = 0; round < 12; round++)
            {
                // Without its own statistics, a changed segment still has those from before its deletes.
                if (round % 4 == 3)
                {
                    foreach (string statistics in Directory.GetFiles(_dir, "seg_*_gen_*.stats.json"))
                        File.Delete(statistics);
                }
                // Already deleted for searches, so this must not count twice.
                if (softDeleted.Count > 2)
                    writer.DeleteDocuments(new TermQuery("id", softDeleted.Dequeue()));

                for (int i = 0; i < 6; i++)
                {
                    string id = random.Next(next).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    switch (random.Next(5))
                    {
                        case 0: writer.DeleteDocuments(new TermQuery("id", id)); break;
                        case 1:
                            writer.SoftDeleteDocuments(new TermQuery("id", id));
                            softDeleted.Enqueue(id);
                            break;
                        case 2: writer.DeleteDocuments((Query)new RangeQuery("number", random.Next(200), random.Next(200))); break;
                        case 3: writer.UpdateDocument("id", id, Make(int.Parse(id, System.Globalization.CultureInfo.InvariantCulture))); break;
                        default: writer.AddDocument(Make(next++)); break;
                    }
                }
                // Deletes are also applied for a searcher, before the commit that keeps them.
                if (random.Next(2) == 0)
                    writer.GetNrtSegments();
                writer.Commit();

                foreach (SegmentInfo segment in writer.GetNrtSegments())
                {
                    string path = SegmentStats.GetStatsPathForRead(_dir, segment.SegmentId, segment.DelGeneration);
                    SegmentStats stored = Assert.IsType<SegmentStats>(SegmentStats.TryLoadFrom(path));
                    using var reader = new SegmentReader(dir, segment);
                    SegmentStats counted = SegmentStats.FromSegmentReader(reader);
                    Assert.Equal((counted.TotalDocCount, counted.LiveDocCount), (stored.TotalDocCount, stored.LiveDocCount));
                    Assert.Equal(counted.FieldDocCounts.OrderBy(static field => field.Key), stored.FieldDocCounts.OrderBy(static field => field.Key));
                    Assert.Equal(counted.FieldLengthSums.OrderBy(static field => field.Key), stored.FieldLengthSums.OrderBy(static field => field.Key));
                    if (segment.DelGeneration is not null)
                        checkedFiles.Add(path);
                }
            }
        }
        Assert.True(checkedFiles.Count > 20, $"Only {checkedFiles.Count} changed segments were checked.");

        LeanDocument Make(int id)
        {
            var document = CreateSparseDoc(
                random.Next(4) == 0 ? null : string.Join(' ', Enumerable.Range(0, random.Next(12)).Select(static word => "word" + word)),
                random.Next(3) == 0 ? "title" : null);
            document.Add(new StringField("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            document.Add(new NumericField("number", random.Next(100) == 0 ? 1 : 1_000 + id));
            if (random.Next(2) == 0)
                document.Add(new StringField("tag", "tag" + (id % 5)));
            return document;
        }
    }

    [Fact(DisplayName = "Statistics: Deleting One Document Does Not Read Every ID")]
    public void Statistics_DeletingOneDocument_DoesNotReadEveryId()
    {
        const int documents = 20_000;
        using var dir = new MMapDirectory(_dir);
        using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = documents, MergePolicy = NoMergePolicy.Instance });
        for (int i = 0; i < documents; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", $"document-{i}", stored: false));
            writer.AddDocument(document);
        }
        writer.Commit();
        writer.DeleteDocuments(new TermQuery("id", "document-1"));
        writer.Commit();

        writer.DeleteDocuments(new TermQuery("id", "document-2"));
        long before = GC.GetAllocatedBytesForCurrentThread();
        writer.Commit();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // The IDs alone take more than 1 MB as strings.
        Assert.InRange(allocated, 0, 700_000);
    }

    /// <summary>
    /// Verifies a corrupt field-length frame fails structurally and a repaired frame can be read by the same reader.
    /// </summary>
    [Theory(DisplayName = "Statistics: Exact values count each document that has the field, however many values it has")]
    [InlineData(1, 60)]
    [InlineData(2, 700)]
    [InlineData(3, 700)]
    public void Statistics_OfExactValues_CountDocumentsWithTheField(int seed, int documents)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        // The name of the first field is the start of the second. Few documents have the first, and all but the last the third.
        var added = Enumerable.Range(0, documents).Select(i => new Dictionary<string, string[]>
        {
            ["town"] = [.. Enumerable.Range(0, random.Next(6) == 0 ? random.Next(1, 4) : 0).Select(_ => "t" + random.Next(300))],
            ["towns"] = random.Next(2) == 0 ? ["t" + random.Next(300), "same"] : [],
            ["country"] = i < documents - 1 ? ["GB"] : [],
        }).ToArray();

        var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        for (int i = 0; i < documents; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            foreach (var (field, values) in added[i])
            {
                foreach (string value in values)
                    document.Add(new StringField(field, value));
            }

            writer.AddDocument(document);
            if (i == documents / 3)
                writer.Commit();
        }

        writer.Commit();
        AssertCounts(added);
        writer.DeleteDocuments(new TermQuery("id", "3"));
        writer.DeleteDocuments(new TermQuery("town", "t7"));
        writer.Commit();
        var kept = added.Where((document, i) => i != 3 && !document["town"].Contains("t7")).ToArray();
        AssertCounts(kept);
        writer.ForceMerge(1);
        AssertCounts(kept);

        void AssertCounts(Dictionary<string, string[]>[] expected)
        {
            using var searcher = new IndexSearcher(directory);
            Assert.Equal(expected.Length, searcher.Stats.GetFieldDocCount("id"));
            foreach (string field in (string[])["town", "towns", "country"])
                Assert.Equal(expected.Count(document => document[field].Length > 0), searcher.Stats.GetFieldDocCount(field));
        }
    }

    [Fact(DisplayName = "Segment Reader: Corrupt Field Lengths Can Be Retried")]
    public void SegmentReader_CorruptFieldLengthsCanBeRetried()
    {
        var dir = new MMapDirectory(_dir);
        SegmentInfo segmentInfo;
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            writer.AddDocument(CreateDoc("alpha beta"));
            writer.Commit();
            segmentInfo = writer.GetNrtSegments()[0];
        }

        string path = Path.Combine(_dir, segmentInfo.SegmentId + ".fln");
        byte[] validBytes = File.ReadAllBytes(path);
        byte[] corruptBytes = (byte[])validBytes.Clone();
        corruptBytes[^1] ^= 0x01;
        File.WriteAllBytes(path, corruptBytes);

        var exception = Assert.Throws<InvalidDataException>(
            () => new SegmentReader(dir, segmentInfo));
        Assert.Equal(CodecFileErrorCode.ChecksumMismatch, Assert.IsType<CodecFileException>(exception.InnerException).ErrorCode);

        File.WriteAllBytes(path, validBytes);
        using var reader = new SegmentReader(dir, segmentInfo);
        Assert.True(reader.TryGetFieldLengths("body", out var lengths));
        Assert.Equal([2], lengths);
    }

    [Fact(DisplayName = "Statistics: Unversioned Sidecars Are Recomputed")]
    public void Statistics_UnversionedSidecarsAreRejected()
    {
        string indexStatsPath = IndexStats.GetStatsPath(_dir, 1);
        File.WriteAllText(indexStatsPath,
            "{\"totalDocCount\":1,\"liveDocCount\":1,\"avgFieldLengths\":{\"body\":1},\"fieldDocCounts\":{\"body\":1},\"fieldLengthSums\":{\"body\":1}}");
        Assert.Null(IndexStats.TryLoadFrom(indexStatsPath));

        string segmentStatsPath = SegmentStats.GetStatsPath(_dir, "seg_0");
        File.WriteAllText(segmentStatsPath,
            "{\"totalDocCount\":1,\"liveDocCount\":1,\"fieldLengthSums\":{\"body\":1},\"fieldDocCounts\":{\"body\":1}}");
        Assert.Null(SegmentStats.TryLoadFrom(segmentStatsPath));
    }

    [Fact(DisplayName = "Statistics: Legacy Segments Derive Field Presence From Postings")]
    public void Statistics_LegacySegmentsDeriveFieldPresenceFromPostings()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            UseCompoundFile = false,
        }))
        {
            writer.AddDocument(CreateSparseDoc(bodyText: "alpha beta"));
            writer.AddDocument(CreateSparseDoc(titleText: "middle"));
            writer.Commit();
        }

        MakeOlderSegment();
        File.Delete(IndexStats.GetStatsPath(_dir, 1));

        SegmentInfo legacySegment = SegmentInfo.ReadFrom(Path.Combine(_dir, "seg_0.seg"));
        using var legacyReader = new SegmentReader(dir, legacySegment);
        int expectedBodyLength = legacyReader.GetFieldLength(0, "body");
        int expectedTitleLength = legacyReader.GetFieldLength(1, "title");

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(2, searcher.Stats.LiveDocCount);
        Assert.Equal(1, searcher.Stats.GetFieldDocCount("body"));
        Assert.Equal((2, 1), (expectedBodyLength, expectedTitleLength));
        Assert.Equal(expectedBodyLength, searcher.Stats.GetFieldLengthSum("body"));
        Assert.Equal(1, searcher.Stats.GetFieldDocCount("title"));
        Assert.Equal(expectedTitleLength, searcher.Stats.GetFieldLengthSum("title"));
    }

    [Fact(DisplayName = "Ranking: An old index without exact field lengths ranks by the lengths in its norms")]
    public void Ranking_WithoutExactLengths_UsesTheLengthsInTheNorms()
    {
        // Each of these lengths survives the one-byte norm, round(255 / (length + 1)), unchanged.
        int[] lengths = [15, 3, 10, 6];
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { UseCompoundFile = false }))
        {
            foreach (int length in lengths)
                writer.AddDocument(CreateDoc("alpha " + string.Join(' ', Enumerable.Range(0, length - 1).Select(static i => $"filler{i}"))));
            writer.Commit();
        }

        var exact = Rank();
        Assert.Equal([1, 3, 2, 0], exact.Select(static hit => hit.DocId));

        MakeOlderSegment();
        File.Delete(IndexStats.GetStatsPath(_dir, 1));
        foreach (string stats in Directory.GetFiles(_dir, "seg_0*stats*"))
            File.Delete(stats);

        Assert.Equal(exact, Rank());
        using var reader = new SegmentReader(dir, SegmentInfo.ReadFrom(Path.Combine(_dir, "seg_0.seg")));
        Assert.Equal(lengths, Enumerable.Range(0, 4).Select(docId => reader.GetFieldLength(docId, "body")));

        (int DocId, float Score)[] Rank()
        {
            using var searcher = new IndexSearcher(dir);
            return searcher.Search(new TermQuery("body", "alpha"), 10).ScoreDocs
                .Select(static hit => (hit.DocId, hit.Score)).ToArray();
        }
    }

    [Fact(DisplayName = "Merge Stats: Retained Soft Deletes Keep Exact Field Presence")]
    public void MergeStats_RetainedSoftDeletesKeepExactFieldPresence()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            MaxBufferedDocs = 2,
            MergeThreshold = 100,
            MergePolicy = NoMergePolicy.Instance,
            SoftDeletesEnabled = true,
            SoftDeleteRetentionSeconds = 3600,
        }))
        {
            writer.AddDocument(CreateSparseDoc(bodyText: "alpha beta"));
            writer.AddDocument(CreateSparseDoc(titleText: "middle"));
            writer.Commit();

            writer.AddDocument(CreateSparseDoc(bodyText: "gamma"));
            writer.AddDocument(CreateSparseDoc(titleText: "omega psi"));
            writer.Commit();

            Assert.Equal(2, writer.GetNrtSegments().Count);
            writer.SoftDeleteDocuments(new TermQuery("body", "alpha"));
            writer.SoftDeleteDocuments(new TermQuery("title", "omega"));
            writer.Commit();

            Assert.Equal(2, writer.ForceMerge(1));
            writer.Commit();
        }

        SegmentInfo mergedSegment = Assert.Single(Directory.GetFiles(_dir, "seg_*.seg")
            .Select(SegmentInfo.ReadFrom));
        Assert.Equal(4, mergedSegment.DocCount);
        Assert.Equal(2, mergedSegment.LiveDocCount);

        SegmentStats mergedStats = Assert.IsType<SegmentStats>(
            SegmentStats.TryLoadFrom(SegmentStats.GetStatsPath(_dir, mergedSegment.SegmentId)));
        Assert.Equal(1, mergedStats.FieldDocCounts["body"]);
        Assert.Equal(1, mergedStats.FieldLengthSums["body"]);
        Assert.Equal(1, mergedStats.FieldDocCounts["title"]);
        Assert.Equal(1, mergedStats.FieldLengthSums["title"]);

        using var searcher = new IndexSearcher(dir);
        IndexStats commitStats = Assert.IsType<IndexStats>(
            IndexStats.TryLoadFrom(IndexStats.GetStatsPath(_dir, searcher.CommitGeneration)));
        AssertSparseLiveStats(commitStats);
    }

    /// <summary>
    /// Verifies the Commit Stats: Uses Per Segment Stats Without Opening Old Segment Data scenario.
    /// </summary>
    [Fact(DisplayName = "Commit Stats: Uses Per Segment Stats Without Opening Old Segment Data")]
    public void CommitStats_UsesPerSegmentStatsWithoutOpeningOldSegmentData()
    {
        var dir = new MMapDirectory(_dir);
        using var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            MaxBufferedDocs = 100,
            MergeThreshold = 100,
        });

        writer.AddDocument(CreateDoc("alpha"));
        writer.Commit();

        var firstSegmentStatsPath = SegmentStats.GetStatsPath(_dir, "seg_0");
        Assert.True(File.Exists(firstSegmentStatsPath));

        // The files have to exist for the commit, and reading them would fail.
        File.WriteAllBytes(Path.Combine(_dir, "seg_0.dic"), [0]);
        File.WriteAllBytes(Path.Combine(_dir, "seg_0.pos"), [0]);

        writer.AddDocument(CreateDoc("beta"));
        writer.Commit();

        var stats = IndexStats.TryLoadFrom(IndexStats.GetStatsPath(_dir, 2));
        Assert.NotNull(stats);
        Assert.Equal(2, stats.TotalDocCount);
        Assert.Equal(2, stats.LiveDocCount);
    }

    /// <summary>
    /// Verifies the Missing Stats File: Falls Back To Recomputation scenario.
    /// </summary>
    [Fact(DisplayName = "Missing Stats File: Falls Back To Recomputation")]
    public void MissingStatsFile_FallsBackToRecomputation()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            writer.AddDocument(CreateDoc("one two three"));
            writer.AddDocument(CreateDoc("one two"));
            writer.AddDocument(CreateDoc("gone"));
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("body", "gone"));
            writer.Commit();
        }

        var expected = IndexStats.TryLoadFrom(IndexStats.GetStatsPath(_dir, 2))!;
        File.Delete(IndexStats.GetStatsPath(_dir, 2));

        using var searcher = new IndexSearcher(dir);
        Assert.Equal((3, 2), (searcher.Stats.TotalDocCount, searcher.Stats.LiveDocCount));
        Assert.Equal((expected.GetFieldDocCount("body"), expected.GetFieldLengthSum("body"), expected.GetAvgFieldLength("body")),
            (searcher.Stats.GetFieldDocCount("body"), searcher.Stats.GetFieldLengthSum("body"), searcher.Stats.GetAvgFieldLength("body")));
        Assert.Equal((2, 5L, 2.5f), (searcher.Stats.GetFieldDocCount("body"), searcher.Stats.GetFieldLengthSum("body"), searcher.Stats.GetAvgFieldLength("body")));
    }

    /// <summary>
    /// Verifies the Corrupt Stats File: Falls Back To Recomputation scenario.
    /// </summary>
    [Fact(DisplayName = "Corrupt Stats File: Falls Back To Recomputation")]
    public void CorruptStatsFile_FallsBackToRecomputation()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            writer.AddDocument(CreateDoc("one two three"));
            writer.AddDocument(CreateDoc("one two"));
            writer.AddDocument(CreateDoc("gone"));
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("body", "gone"));
            writer.Commit();
        }

        var expected = IndexStats.TryLoadFrom(IndexStats.GetStatsPath(_dir, 2))!;
        File.WriteAllText(IndexStats.GetStatsPath(_dir, 2), "NOT VALID JSON{{{");

        using var searcher = new IndexSearcher(dir);
        Assert.Equal((3, 2), (searcher.Stats.TotalDocCount, searcher.Stats.LiveDocCount));
        Assert.Equal((expected.GetFieldDocCount("body"), expected.GetFieldLengthSum("body"), expected.GetAvgFieldLength("body")),
            (searcher.Stats.GetFieldDocCount("body"), searcher.Stats.GetFieldLengthSum("body"), searcher.Stats.GetAvgFieldLength("body")));
        Assert.Equal((2, 5L, 2.5f), (searcher.Stats.GetFieldDocCount("body"), searcher.Stats.GetFieldLengthSum("body"), searcher.Stats.GetAvgFieldLength("body")));
    }

    /// <summary>
    /// Verifies the Stats File: Round-trip Preserves Field Data scenario.
    /// </summary>
    [Fact(DisplayName = "Stats File: Round-trip Preserves Field Data")]
    public void StatsFile_RoundTrip_PreservesFieldData()
    {
        var avgLengths = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["title"] = 5.2f,
            ["body"] = 142.7f,
        };
        var docCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["title"] = 9800,
            ["body"] = 9500,
        };
        var original = new IndexStats(10000, 9800, avgLengths, docCounts,
            new Dictionary<string, long>(StringComparer.Ordinal) { ["title"] = 50000, ["body"] = 1350000 });

        var path = Path.Combine(_dir, "test_stats.json");
        original.WriteTo(path);

        var loaded = IndexStats.TryLoadFrom(path);
        Assert.NotNull(loaded);
        Assert.Equal(10000, loaded.TotalDocCount);
        Assert.Equal(9800, loaded.LiveDocCount);
        Assert.Equal(5.2f, loaded.GetAvgFieldLength("title"));
        Assert.Equal(142.7f, loaded.GetAvgFieldLength("body"));
        Assert.Equal(9800, loaded.GetFieldDocCount("title"));
        Assert.Equal(9500, loaded.GetFieldDocCount("body"));
        Assert.Equal((50_000L, 1_350_000L), (loaded.GetFieldLengthSum("title"), loaded.GetFieldLengthSum("body")));
        Assert.Equal((0, 0L), (loaded.GetFieldDocCount("other"), loaded.GetFieldLengthSum("other")));
    }

    /// <summary>
    /// Verifies the Old Stats Files: Pruned By Deletion Policy scenario.
    /// </summary>
    [Fact(DisplayName = "Old Stats Files: Pruned By Deletion Policy")]
    public void OldStatsFiles_PrunedByDeletionPolicy()
    {
        var dir = new MMapDirectory(_dir);
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        writer.AddDocument(CreateDoc("first"));
        writer.Commit();

        writer.AddDocument(CreateDoc("second"));
        writer.Commit();

        Assert.False(File.Exists(IndexStats.GetStatsPath(_dir, 1)),
            "stats_1.json should be deleted by KeepLatestCommitPolicy");
        Assert.True(File.Exists(IndexStats.GetStatsPath(_dir, 2)),
            "stats_2.json should remain");
    }

    /// <summary>
    /// Verifies the Empty Index: Returns Empty Stats scenario.
    /// </summary>
    [Fact(DisplayName = "Empty Index: Returns Empty Stats")]
    public void EmptyIndex_ReturnsEmptyStats()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            writer.Commit();
        }

        var stats = IndexStats.TryLoadFrom(IndexStats.GetStatsPath(_dir, 1));
        Assert.NotNull(stats);
        Assert.Equal(0, stats.TotalDocCount);
        Assert.Equal(0, stats.LiveDocCount);
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(IndexStats.GetStatsPath(_dir, 1)));
        Assert.All(json.RootElement.EnumerateObject().Where(static property => property.Value.ValueKind == System.Text.Json.JsonValueKind.Object),
            static property => Assert.Empty(property.Value.EnumerateObject()));
    }

    private static LeanDocument CreateDoc(string bodyText)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("body", bodyText));
        return doc;
    }

    private static LeanDocument CreateSparseDoc(string? bodyText = null, string? titleText = null)
    {
        var doc = new LeanDocument();
        if (bodyText is not null)
            doc.Add(new TextField("body", bodyText));
        if (titleText is not null)
            doc.Add(new TextField("title", titleText));
        return doc;
    }

    private static void AssertSparseLiveStats(IndexStats stats)
    {
        Assert.Equal(4, stats.TotalDocCount);
        Assert.Equal(2, stats.LiveDocCount);
        Assert.Equal(1, stats.GetFieldDocCount("body"));
        Assert.Equal(1, stats.GetFieldLengthSum("body"));
        Assert.Equal(1.0f, stats.GetAvgFieldLength("body"));
        Assert.Equal(1, stats.GetFieldDocCount("title"));
        Assert.Equal(1, stats.GetFieldLengthSum("title"));
        Assert.Equal(1.0f, stats.GetAvgFieldLength("title"));
    }

    // Segments from before exact field lengths have neither that file nor a record of their files.
    private void MakeOlderSegment()
    {
        File.Delete(Path.Combine(_dir, "seg_0.fln"));
        Foundation.OldIndexFormat.RemoveFileRecords(_dir);
    }
}
