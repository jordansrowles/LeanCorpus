using System.Text.Json;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Contains unit tests for Crash Recovery.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public class CrashRecoveryTests : IDisposable
{
    private readonly string _dir;

    public CrashRecoveryTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_recovery_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    /// <summary>
    /// Verifies the Empty Directory: Starts Clean Index scenario.
    /// </summary>
    [Fact(DisplayName = "Empty Directory: Starts Clean Index")]
    public void EmptyDirectory_StartsCleanIndex()
    {
        // Arrange — empty directory, no commit files
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        // Assert — index works
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var results = searcher.Search(new TermQuery("body", "hello"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
    }

    [Fact(DisplayName = "Recovery: accepts a current canonical compound segment")]
    public void RecoverLatestCommit_AcceptsCurrentCanonicalCompoundSegment()
    {
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, UseCompoundFile = true }))
        {
            writer.AddDocument(CreateDocument("canonical recovery frame"));
            writer.Commit();
        }

        var recovery = IndexRecovery.RecoverLatestCommit(_dir, cleanupOrphans: false);

        Assert.NotNull(recovery);
        Assert.Equal(1, recovery.Generation);
        Assert.Single(recovery.SegmentIds);
        Assert.Single(Directory.GetFiles(_dir, "*.cfs"));
    }

    /// <summary>
    /// Verifies the Corrupt Latest Commit: Falls Back To Previous Generation scenario.
    /// </summary>
    [Fact(DisplayName = "Corrupt Latest Commit: Falls Back To Previous Generation")]
    public void CorruptLatestCommit_FallsBackToPreviousGeneration()
    {
        // Arrange — create 2 valid commits, keeping both generations
        var config = new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            DeletionPolicy = new KeepLastNCommitsPolicy(2)
        };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var doc1 = new LeanDocument();
            doc1.Add(new TextField("body", "first commit"));
            writer.AddDocument(doc1);
            writer.Commit(); // segments_1

            var doc2 = new LeanDocument();
            doc2.Add(new TextField("body", "second commit"));
            writer.AddDocument(doc2);
            writer.Commit(); // segments_2
        }

        // Corrupt segments_2
        var segments2 = Path.Combine(_dir, "segments_2");
        Assert.True(File.Exists(segments2));
        File.WriteAllText(segments2, "NOT_VALID_JSON{{{");

        // Act — re-open should fall back to segments_1
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var results = searcher.Search(new TermQuery("body", "first"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
        Assert.Equal(1, searcher.CommitGeneration);
        Assert.Equal((1, 1), (searcher.Stats.TotalDocCount, searcher.GetSegmentReaders().Count));
        Assert.Equal(0, searcher.Search(new TermQuery("body", "second"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Corrupt Latest Deletion Commit: Fallback Restores Previous Deletion State")]
    public void CorruptLatestDeletionCommit_FallbackRestoresPreviousDeletionState()
    {
        var config = new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            DeletionPolicy = new KeepLastNCommitsPolicy(2),
            MergePolicy = NoMergePolicy.Instance,
            MaxBufferedDocs = 100,
            MergeThreshold = 100
        };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            writer.AddDocument(CreateDocument("survivor"));
            writer.AddDocument(CreateDocument("target"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "target"));
            writer.Commit();
        }

        File.WriteAllText(Path.Combine(_dir, "segments_2"), "NOT_VALID_JSON{{{");

        var recovery = IndexRecovery.RecoverLatestCommit(_dir, cleanupOrphans: false);
        Assert.NotNull(recovery);
        Assert.True(recovery.WasFallback);
        Assert.Equal(1, recovery.Generation);

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        Assert.Equal(1, searcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(2, searcher.Stats.LiveDocCount);
    }

    [Fact(DisplayName = "Recovery: missing selected deletion file rejects latest commit")]
    public void RecoverLatestCommit_MissingSelectedDeletionFile_FallsBackToPriorValidCommit()
    {
        var (deletedSegment, deletionGeneration) = WriteThreeCommitsDeletingVictim();
        string selectedDeletionPath = Path.Combine(
            _dir,
            $"{deletedSegment.SegmentId}_gen_{deletionGeneration}.del");
        Assert.True(File.Exists(selectedDeletionPath));
        File.Delete(selectedDeletionPath);

        IndexRecovery.RecoveryResult recovery = IndexRecovery.RecoverLatestCommit(_dir, cleanupOrphans: false)
            ?? throw new InvalidOperationException("Expected the earlier valid commit to remain recoverable.");

        Assert.True(recovery.WasFallback);
        Assert.Equal(2, recovery.Generation);
        Assert.Equal(2, recovery.SegmentIds.Count);

        using var fallbackSearcher = new IndexSearcher(new MMapDirectory(_dir));
        Assert.Equal(1, fallbackSearcher.Search(new TermQuery("body", "victim"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Recovery: unselected deletion generation does not reject latest commit")]
    public void RecoverLatestCommit_UnreadableUnselectedDeletionGeneration_KeepsLatestCommit()
    {
        // A superseded generation can be pruned, or a pending one torn, while a reader validates the
        // commit. Neither belongs to the commit, so neither may make recovery reject it.
        var (deletedSegment, deletionGeneration) = WriteThreeCommitsDeletingVictim();
        File.WriteAllBytes(
            Path.Combine(_dir, $"{deletedSegment.SegmentId}_gen_{deletionGeneration + 1}.del"),
            [0x4c, 0x43, 0x01, 0x02, 0x03]);

        IndexRecovery.RecoveryResult recovery = IndexRecovery.RecoverLatestCommit(_dir, cleanupOrphans: false)
            ?? throw new InvalidOperationException("Expected the latest commit to remain recoverable.");

        Assert.False(recovery.WasFallback);
        Assert.Equal(3, recovery.Generation);

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        Assert.Equal(0, searcher.Search(new TermQuery("body", "victim"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    // Commits one document, then a second, then deletes the second, and returns the segment whose
    // deletion generation the latest commit selects.
    private (SegmentInfo Segment, int DeletionGeneration) WriteThreeCommitsDeletingVictim()
    {
        var config = new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            DeletionPolicy = new KeepLastNCommitsPolicy(3),
            MergePolicy = NoMergePolicy.Instance,
            MaxBufferedDocs = 1,
            MergeThreshold = 100,
        };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            writer.AddDocument(CreateDocument("first generation"));
            writer.Commit();

            writer.AddDocument(CreateDocument("later victim"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "victim"));
            writer.Commit();
        }

        SegmentInfo deletedSegment = IndexRecovery.RecoverLatestCommit(_dir, cleanupOrphans: false)!
            .SegmentInfos
            .Single(static segment => segment.LiveDocCount < segment.DocCount);
        int deletionGeneration = deletedSegment.DelGeneration
            ?? throw new InvalidOperationException("The latest commit did not select a deletion generation.");
        return (deletedSegment, deletionGeneration);
    }

    [Fact(DisplayName = "Recovery: corrupt optional codec file falls back and reports fallback")]
    public void RecoverLatestCommit_CorruptOptionalCodecFile_FallsBackAndReportsFallback()
    {
        var config = new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            DeletionPolicy = new KeepLastNCommitsPolicy(2)
        };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var first = CreateDocument("first generation");
            first.Add(new NumericField("price", 1));
            writer.AddDocument(first);
            writer.Commit();

            var second = CreateDocument("second generation");
            second.Add(new NumericField("price", 2));
            writer.AddDocument(second);
            writer.Commit();
        }

        var latestCommit = JsonSerializer.Deserialize<JsonElement>(
            CommitFileFormat.ReadJson(Path.Combine(_dir, "segments_2")));
        var latestSegments = latestCommit.GetProperty("Segments");
        string latestSegment = latestSegments[latestSegments.GetArrayLength() - 1].GetString()!;
        string docValuesPath = Path.Combine(_dir, latestSegment + ".dvn");
        byte[] bytes = File.ReadAllBytes(docValuesPath);
        bytes[^17] ^= 0x5a;
        File.WriteAllBytes(docValuesPath, bytes);

        var recovery = IndexRecovery.RecoverLatestCommit(_dir, cleanupOrphans: false);

        Assert.NotNull(recovery);
        Assert.Equal(1, recovery.Generation);
        Assert.True(recovery.WasFallback);
    }

    [Fact(DisplayName = "Recovery: corrupt legacy headerless numeric sidecar falls back")]
    public void RecoverLatestCommit_CorruptLegacyHeaderlessNumericSidecar_FallsBack()
    {
        var config = new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            DeletionPolicy = new KeepLastNCommitsPolicy(2)
        };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var first = CreateDocument("first headerless generation");
            first.Add(new NumericField("price", 1));
            writer.AddDocument(first);
            writer.Commit();

            var second = CreateDocument("second headerless generation");
            second.Add(new NumericField("price", 2));
            writer.AddDocument(second);
            writer.Commit();
        }

        var latestCommit = JsonSerializer.Deserialize<JsonElement>(
            CommitFileFormat.ReadJson(Path.Combine(_dir, "segments_2")));
        var latestSegments = latestCommit.GetProperty("Segments");
        string latestSegment = latestSegments[latestSegments.GetArrayLength() - 1].GetString()!;
        string numericIndexPath = Path.Combine(_dir, latestSegment + ".num");
        byte[] canonicalBytes = File.ReadAllBytes(numericIndexPath);
        byte[] corruptLegacyBody;
        using (var input = new IndexInput(numericIndexPath))
        using (var frame = CodecFileReader.Open(
                   input,
                   CodecCatalog.Default.GetFile("leancorpus.numeric-structures.numeric-index")))
        {
            corruptLegacyBody = canonicalBytes
                .AsSpan(checked((int)frame.Metadata.BodyStart), checked((int)frame.Metadata.BodyLength - 1))
                .ToArray();
        }
        File.WriteAllBytes(numericIndexPath, corruptLegacyBody);

        var recovery = IndexRecovery.RecoverLatestCommit(_dir, cleanupOrphans: false);

        Assert.NotNull(recovery);
        Assert.Equal(1, recovery.Generation);
        Assert.True(recovery.WasFallback);
    }

    /// <summary>
    /// Verifies the Latest Commit With Mismatched Generation: Falls Back To Previous Generation scenario.
    /// </summary>
    [Fact(DisplayName = "Latest Commit With Mismatched Generation: Falls Back To Previous Generation")]
    public void LatestCommitWithMismatchedGeneration_FallsBackToPreviousGeneration()
    {
        var config = new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            DeletionPolicy = new KeepLastNCommitsPolicy(2)
        };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            writer.AddDocument(CreateDocument("first generation"));
            writer.Commit();

            writer.AddDocument(CreateDocument("second generation"));
            writer.Commit();
        }

        var segments2 = Path.Combine(_dir, "segments_2");
        var json = Rowles.LeanCorpus.Index.CommitFileFormat.ReadJson(segments2);
        var commit = JsonSerializer.Deserialize<JsonElement>(json);
        var corruptCommit = Rowles.LeanCorpus.Index.CommitFileFormat.Wrap(JsonSerializer.Serialize(new
        {
            Segments = commit.GetProperty("Segments"),
            Generation = 999,
            ContentToken = commit.GetProperty("ContentToken").GetInt64()
        }));
        File.WriteAllText(segments2, corruptCommit);

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        Assert.Equal(1, searcher.Search(new TermQuery("body", "first"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "second"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.CommitGeneration);
        Assert.Equal((1, 1), (searcher.Stats.TotalDocCount, searcher.GetSegmentReaders().Count));
        Assert.Equal(0, searcher.Search(new TermQuery("body", "second"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies the Partial Temp Commit: Is Ignored And Stable Commit Remains Searchable scenario.
    /// </summary>
    [Fact(DisplayName = "Partial Temp Commit: Is Ignored And Stable Commit Remains Searchable")]
    public void PartialTempCommit_IsIgnoredAndStableCommitRemainsSearchable()
    {
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            writer.AddDocument(CreateDocument("stable commit"));
            writer.Commit();
        }

        File.WriteAllText(Path.Combine(_dir, "segments_99.tmp"), "{\"Segments\":[\"missing\"],");

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var results = searcher.Search(new TermQuery("body", "stable"), 10, TestContext.Current.CancellationToken);

        Assert.Equal(1, results.TotalHits);
    }

    /// <summary>
    /// Verifies the Corrupt Stats File: Falls Back To Recomputed Search Stats scenario.
    /// </summary>
    [Fact(DisplayName = "Corrupt Stats File: Falls Back To Recomputed Search Stats")]
    public void CorruptStatsFile_FallsBackToRecomputedSearchStats()
    {
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            writer.AddDocument(CreateDocument("alpha"));
            writer.AddDocument(CreateDocument("bravo"));
            writer.Commit();
        }

        File.WriteAllText(Path.Combine(_dir, "stats_1.json"), "not valid json");

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        Assert.Equal(2, searcher.Stats.LiveDocCount);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "alpha"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies the Orphaned Segment Files: Cleaned Up On Startup scenario.
    /// </summary>
    [Fact(DisplayName = "Orphaned Segment Files: Cleaned Up On Startup")]
    public void OrphanedSegmentFiles_CleanedUpOnStartup()
    {
        // Arrange — create an index with 1 commit
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "real segment"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        // Plant orphaned segment files (segment not referenced by any commit)
        var orphanId = "orphan_99";
        File.WriteAllText(Path.Combine(_dir, orphanId + ".seg"), "fake");
        File.WriteAllText(Path.Combine(_dir, orphanId + ".dic"), "fake");
        File.WriteAllText(Path.Combine(_dir, orphanId + ".pos"), "fake");

        // Act — re-open triggers recovery which cleans orphans
        using var writer2 = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });

        // Assert — orphaned files removed
        Assert.False(File.Exists(Path.Combine(_dir, orphanId + ".seg")));
        Assert.False(File.Exists(Path.Combine(_dir, orphanId + ".dic")));
        Assert.False(File.Exists(Path.Combine(_dir, orphanId + ".pos")));
    }

    /// <summary>
    /// Verifies the Temp Files: Cleaned Up On Startup scenario.
    /// </summary>
    [Fact(DisplayName = "Temp Files: Cleaned Up On Startup")]
    public void TempFiles_CleanedUpOnStartup()
    {
        // Arrange — create an index, then leave temp files behind
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "data"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        // Simulate interrupted commit temp files
        File.WriteAllText(Path.Combine(_dir, "segments_99.tmp"), "partial");
        File.WriteAllText(Path.Combine(_dir, "migration_state.json.tmp"), "partial");
        File.WriteAllText(Path.Combine(_dir, "seg_0.nrm.0123456789abcdef0123456789abcdef.codec.tmp"), "partial");
        File.WriteAllText(Path.Combine(_dir, "data.tmp"), "partial");

        // Act
        using var writer2 = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });

        // Assert: recognised temp files are removed, unrelated temp files are left alone.
        Assert.False(File.Exists(Path.Combine(_dir, "segments_99.tmp")));
        Assert.False(File.Exists(Path.Combine(_dir, "migration_state.json.tmp")));
        Assert.False(File.Exists(Path.Combine(_dir, "seg_0.nrm.0123456789abcdef0123456789abcdef.codec.tmp")));
        Assert.True(File.Exists(Path.Combine(_dir, "data.tmp")));
    }

    [Fact(DisplayName = "Recovery: custom catalogue temporary files are cleaned up")]
    public void RecoverLatestCommit_CustomCatalogue_CleansCustomTemporaryFile()
    {
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            writer.AddDocument(CreateDocument("custom catalogue"));
            writer.Commit();
        }

        var customDescriptor = new CodecFileDescriptor(
            "example.custom.data",
            "example.custom",
            "Example custom data",
            CodecFileMatcher.Extension(".custom"),
            currentFormatVersion: null,
            temporaryFileMatchers: [CodecFileMatcher.ExtensionWithTrailingSuffix(".custom", ".codec.staging")]);
        var catalog = new CodecCatalogBuilder()
            .AddBuiltIns()
            .Add(new CodecFamilyDescriptor("example.custom", "Example custom", [customDescriptor]))
            .Build();
        string temporaryPath = Path.Combine(_dir, "segment.custom.codec.staging");
        File.WriteAllText(temporaryPath, "partial");

        var recovery = IndexRecovery.RecoverLatestCommit(_dir, catalog: catalog);

        Assert.NotNull(recovery);
        Assert.False(File.Exists(temporaryPath));
    }

    /// <summary>
    /// Verifies the Delete Commit And Reopen: Deleted Document Remains Deleted scenario.
    /// </summary>
    [Fact(DisplayName = "Delete Commit And Reopen: Deleted Document Remains Deleted")]
    public void DeleteCommitAndReopen_DeletedDocumentRemainsDeleted()
    {
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            writer.AddDocument(CreateDocument("keep survivor"));
            writer.AddDocument(CreateDocument("delete victim"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "victim"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        Assert.Equal(1, searcher.Search(new TermQuery("body", "survivor"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "victim"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Stats.LiveDocCount);
    }

    /// <summary>
    /// Verifies the Latest Commit Missing Segment: Falls Back To Previous Generation scenario.
    /// </summary>
    [Fact(DisplayName = "Latest Commit Missing Segment: Falls Back To Previous Generation")]
    public void LatestCommitMissingSegment_FallsBackToPreviousGeneration()
    {
        // Arrange — create 2 commits, keeping both generations
        var config = new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            DeletionPolicy = new KeepLastNCommitsPolicy(2)
        };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var doc1 = new LeanDocument();
            doc1.Add(new TextField("body", "first commit"));
            writer.AddDocument(doc1);
            writer.Commit(); // segments_1

            var doc2 = new LeanDocument();
            doc2.Add(new TextField("body", "second commit extra"));
            writer.AddDocument(doc2);
            writer.Commit(); // segments_2
        }

        // Read segments_2 to find its segment IDs, then delete one segment file
        var segments2 = Path.Combine(_dir, "segments_2");
        var json = Rowles.LeanCorpus.Index.CommitFileFormat.ReadJson(segments2);
        var commit = JsonSerializer.Deserialize<JsonElement>(json);
        var segments = commit.GetProperty("Segments");
        var lastSeg = segments[segments.GetArrayLength() - 1].GetString()!;
        File.Delete(Path.Combine(_dir, lastSeg + ".seg"));

        // Act — should fall back to segments_1
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var results = searcher.Search(new TermQuery("body", "first"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
        Assert.Equal(1, searcher.CommitGeneration);
        Assert.Equal((1, 1), (searcher.Stats.TotalDocCount, searcher.GetSegmentReaders().Count));
        Assert.Equal(0, searcher.Search(new TermQuery("body", "second"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies the Latest Commit Missing Dictionary: Falls Back To Previous Generation scenario.
    /// </summary>
    [Fact(DisplayName = "Latest Commit Missing Dictionary: Falls Back To Previous Generation")]
    public void LatestCommitMissingDictionary_FallsBackToPreviousGeneration()
    {
        var config = new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            DeletionPolicy = new KeepLastNCommitsPolicy(2)
        };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var doc1 = new LeanDocument();
            doc1.Add(new TextField("body", "first commit"));
            writer.AddDocument(doc1);
            writer.Commit();

            var doc2 = new LeanDocument();
            doc2.Add(new TextField("body", "second commit extra"));
            writer.AddDocument(doc2);
            writer.Commit();
        }

        var segments2 = Path.Combine(_dir, "segments_2");
        var json = Rowles.LeanCorpus.Index.CommitFileFormat.ReadJson(segments2);
        var commit = JsonSerializer.Deserialize<JsonElement>(json);
        var segments = commit.GetProperty("Segments");
        var lastSeg = segments[segments.GetArrayLength() - 1].GetString()!;
        // Delete a required sidecar (not the .seg) — recovery must still reject this commit.
        File.Delete(Path.Combine(_dir, lastSeg + ".dic"));

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var results = searcher.Search(new TermQuery("body", "first"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
        Assert.Equal(1, searcher.CommitGeneration);
        Assert.Equal((1, 1), (searcher.Stats.TotalDocCount, searcher.GetSegmentReaders().Count));
        Assert.Equal(0, searcher.Search(new TermQuery("body", "second"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies the Orphaned Sidecar Files: Cleaned Up On Startup scenario.
    /// </summary>
    [Fact(DisplayName = "Orphaned Sidecar Files: Cleaned Up On Startup")]
    public void OrphanedSidecarFiles_CleanedUpOnStartup()
    {
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "real segment"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        // Plant an orphan with a mix of sidecars including ones outside the legacy hard-coded list.
        var orphanId = "orphan_77";
        File.WriteAllText(Path.Combine(_dir, orphanId + ".seg"), "fake");
        File.WriteAllText(Path.Combine(_dir, orphanId + ".stats.json"), "fake");
        File.WriteAllText(Path.Combine(_dir, orphanId + ".fln"), "fake");
        File.WriteAllText(Path.Combine(_dir, orphanId + "_v_embedding.vec"), "fake");
        File.WriteAllText(Path.Combine(_dir, orphanId + "_v_embedding.hnsw"), "fake");

        using var writer2 = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });

        Assert.False(File.Exists(Path.Combine(_dir, orphanId + ".seg")));
        Assert.False(File.Exists(Path.Combine(_dir, orphanId + ".stats.json")));
        Assert.False(File.Exists(Path.Combine(_dir, orphanId + ".fln")));
        Assert.False(File.Exists(Path.Combine(_dir, orphanId + "_v_embedding.vec")));
        Assert.False(File.Exists(Path.Combine(_dir, orphanId + "_v_embedding.hnsw")));
    }

    /// <summary>
    /// Verifies the Recovery Result: Null For Empty Directory scenario.
    /// </summary>
    [Fact(DisplayName = "Recovery Result: Null For Empty Directory")]
    public void RecoveryResult_Null_ForEmptyDirectory()
    {
        var emptyDir = RepositoryTemporaryStorage.NewPath("tests", "ll_empty_");
        Directory.CreateDirectory(emptyDir);
        try
        {
            var result = IndexRecovery.RecoverLatestCommit(emptyDir);
            Assert.Null(result);
        }
        finally
        {
            TestDirectoryFixture.TryDeleteDirectory(emptyDir);
        }
    }

    private static LeanDocument CreateDocument(string body)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("body", body));
        return doc;
    }
}
