using System.Reflection;
using System.Reflection.Emit;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Contains unit tests for Index Writer.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexWriterTests : IClassFixture<TestDirectoryFixture>
{
    private static readonly OpCode[] SingleByteOpCodes = new OpCode[0x100];
    private static readonly OpCode[] MultiByteOpCodes = new OpCode[0x100];
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    static IndexWriterTests()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode opCode)
                continue;

            var value = unchecked((ushort)opCode.Value);
            if (value < 0x100)
                SingleByteOpCodes[value] = opCode;
            else if ((value & 0xff00) == 0xfe00)
                MultiByteOpCodes[value & 0xff] = opCode;
        }
    }

    public IndexWriterTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private string SubDir(string name)
    {
        var path = System.IO.Path.Combine(_fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    [Theory(DisplayName = "Index Writer: Buffered documents are flushed before the commit when a limit is reached")]
    [InlineData("documents")]
    [InlineData("memory")]
    public void IndexWriter_FlushesBeforeCommit_WhenALimitIsReached(string limit)
    {
        string path = SubDir($"limit_flush_{limit}");
        var dir = new MMapDirectory(path);
        using var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            IndexingConcurrency = 1,
            MergePolicy = NoMergePolicy.Instance,
            MaxBufferedDocs = limit == "documents" ? 5 : 100_000,
            RamBufferSizeMB = limit == "documents" ? 64 : 0.5,
        });
        int added = 0;

        do
            Add();
        while (FlushedSegments(writer, path) == 0 && added < 5_000);

        Assert.InRange(added, limit == "documents" ? 5 : 100, limit == "documents" ? 5 : 4_999);
        writer.Commit();
        using var searcher = new IndexSearcher(dir);
        Assert.Equal(Enumerable.Range(0, added).Select(static i => $"{i:D5}"), searcher.Stored(new MatchAllDocsQuery(), "id"));

        void Add()
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("id", $"{added:D5}"));
            doc.Add(new TextField("body", $"document {added} with text to fill the buffer"));
            writer.AddDocument(doc);
            added++;
        }
    }

    [Fact(DisplayName = "Index Writer: Commit Writes Segments N File")]
    public void IndexWriter_CommitWritesSegmentsNFile()
    {
        string path = SubDir("commit_test");
        var dir = new MMapDirectory(path);
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello world"));
        writer.AddDocument(doc);
        Assert.Empty(System.IO.Directory.GetFiles(path, "segments_*"));

        writer.Commit();

        Assert.Equal(["segments_1"], System.IO.Directory.GetFiles(path, "segments_*").Select(static file => System.IO.Path.GetFileName(file)));
    }

    [Fact(DisplayName = "Index Writer: Documents that were not committed are gone after closing")]
    public void IndexWriter_CrashBeforeCommit_SegmentNotVisible()
    {
        var dir = new MMapDirectory(SubDir("crash_test"));
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 2 }))
        {
            Add(writer, "committed");
            writer.Commit();
            for (int i = 0; i < 5; i++)
                Add(writer, $"uncommitted {i}");
        }

        using (var searcher = new IndexSearcher(dir))
            Assert.Equal(["committed"], searcher.Stored(new MatchAllDocsQuery(), "id"));
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            Add(writer, "later");
            writer.Commit();
        }
        using (var searcher = new IndexSearcher(dir))
            Assert.Equal(["committed", "later"], searcher.Stored(new MatchAllDocsQuery(), "id"));

        static void Add(IndexWriter writer, string id)
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("id", id));
            writer.AddDocument(doc);
        }
    }

    [Fact(DisplayName = "Flush: Twice the memory limit holds about twice as many documents")]
    public void FlushTriggersAtAccurateRamThreshold()
    {
        int one = DocumentsBeforeFlush(1.0), two = DocumentsBeforeFlush(2.0);

        // Part of the memory does not grow with the documents, so it is a little more than twice.
        Assert.InRange((double)two / one, 1.6, 3.0);

        int DocumentsBeforeFlush(double megabytes)
        {
            string path = SubDir($"accurate_flush_{megabytes}");
            using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig
            {
                IndexingConcurrency = 1,
                RamBufferSizeMB = megabytes,
                MaxBufferedDocs = 100_000,
            });
            int added = 0;
            while (FlushedSegments(writer, path) == 0 && added < 50_000)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"document number {added++} with some text to consume memory"));
                writer.AddDocument(doc);
            }
            Assert.InRange(added, 10, 49_999);
            return added;
        }
    }

    [Fact(DisplayName = "Garbage collection: The engine never asks for one")]
    public void Engine_NeverForcesGarbageCollection()
    {
        const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        MethodBase[] methods =
        [
            .. typeof(IndexWriter).Assembly.GetTypes()
                .SelectMany(static type => type.GetMethods(all).Concat<MethodBase>(type.GetConstructors(all)))
        ];
        // The scan has to find a call that is there.
        Assert.Contains(methods, static method => CallsMethod(method, typeof(GC), nameof(GC.SuppressFinalize)));

        Assert.DoesNotContain(methods, static method => CallsMethod(method, typeof(GC), nameof(GC.Collect)));
    }

    /// <summary>The segments on disk, once the flushes that have started are finished.</summary>
    private static int FlushedSegments(IndexWriter writer, string path)
    {
        lock (writer.WriteLock)
            DwptManager.WaitForPendingFlushes(writer);
        return System.IO.Directory.GetFiles(path, "*.seg").Length;
    }

    private static bool CallsMethod(MethodBase source, Type declaringType, string methodName)
    {
        var body = source.GetMethodBody();
        var il = body?.GetILAsByteArray();
        if (il is null)
            return false;

        int offset = 0;
        while (offset < il.Length)
        {
            OpCode opCode;
            int first = il[offset++];
            if (first == 0xfe)
            {
                if (offset >= il.Length)
                    break;

                opCode = MultiByteOpCodes[il[offset++]];
            }
            else
            {
                opCode = SingleByteOpCodes[first];
            }

            if (opCode.OperandType == OperandType.InlineMethod)
            {
                int token = BitConverter.ToInt32(il, offset);
                offset += 4;
                try
                {
                    var called = source.Module.ResolveMethod(token);
                    if (called?.DeclaringType == declaringType &&
                        string.Equals(called.Name, methodName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                catch (ArgumentException)
                {
                }
                continue;
            }

            offset += GetOperandSize(opCode.OperandType, il, offset);
        }

        return false;
    }

    private static int GetOperandSize(OperandType operandType, byte[] il, int operandOffset)
        => operandType switch
        {
            OperandType.InlineNone => 0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
            OperandType.InlineVar => 2,
            OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineSig
                or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
            OperandType.InlineI8 or OperandType.InlineR => 8,
            OperandType.InlineSwitch => 4 + (BitConverter.ToInt32(il, operandOffset) * 4),
            _ => throw new InvalidOperationException($"Unsupported IL operand type: {operandType}")
        };

    [Theory(DisplayName = "Merge throttle: Indexing waits for merges once there are too many segments")]
    [InlineData(5)]
    [InlineData(0)]
    public void MergeThrottle_KeepsSegmentsBelowTheLimitWhileIndexing(int limit)
    {
        var dir = new MMapDirectory(SubDir($"merge_throttle_{limit}"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            IndexingConcurrency = 1,
            MaxBufferedDocs = 2,
            MergeThrottleSegments = limit,
            MergePolicy = new TieredMergePolicy(2),
        });

        // Without a limit no merge may finish, so indexing gets to the end only if it does not wait for one.
        using var mergesMayRun = new ManualResetEventSlim(limit > 0);
        using var registration = writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point == WriterSyncPoint.MergeStarting)
                Assert.True(mergesMayRun.Wait(TimeSpan.FromSeconds(60)), "Indexing waited for a merge.");
        });
        try
        {
            for (int i = 0; i < 40; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new StringField("id", $"{i:D2}"));
                writer.AddDocument(doc);
            }

            Assert.InRange(writer.GetNrtSegments().Count, limit == 0 ? 20 : 1, limit == 0 ? 20 : limit + 1);
        }
        finally
        {
            mergesMayRun.Set();
        }

        writer.Commit();
        using var searcher = new IndexSearcher(dir);
        Assert.Equal(Enumerable.Range(0, 40).Select(static i => $"{i:D2}"), searcher.Stored(new MatchAllDocsQuery(), "id"));
    }

    /// <summary>
    /// Verifies that Compact force-merges multiple segments into one and reclaims
    /// disk space from soft-deleted documents past their retention window.
    /// </summary>
    [Fact(DisplayName = "Compact force-merges segments and drops expired soft-deletes")]
    public void Compact_ForceMergesSegments_AndDropsExpiredSoftDeletes()
    {
        var dir = new MMapDirectory(SubDir("compact_sd"));
        var config = new IndexWriterConfig
        {
            MaxBufferedDocs = 3,                   // flush every 3 docs to produce multiple segments
            SoftDeletesEnabled = true,
            SoftDeleteRetentionSeconds = 0.001,    // effectively immediate expiry
            MergePolicy = NoMergePolicy.Instance
        };

        using var writer = new IndexWriter(dir, config);

        // Index 12 documents to create 4 segments (3 docs per flush)
        for (int i = 1; i <= 12; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("id", $"doc-{i}"));
            doc.Add(new TextField("body", $"content number {i}"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        // Verify we have multiple segments
        var initialSegFiles = System.IO.Directory.GetFiles(SubDir("compact_sd"), "*.seg");
        Assert.True(initialSegFiles.Length > 1, $"Expected multiple segments, got {initialSegFiles.Length}");

        // Soft-delete documents 1-6
        for (int i = 1; i <= 6; i++)
            writer.SoftDeleteDocuments(new Rowles.LeanCorpus.Search.Queries.TermQuery("id", $"doc-{i}"));
        writer.Commit();

        SoftDeleteTiming.WaitForMillisecondRetention();

        // Compaction should merge all segments into one and drop expired soft deletes.
        int merged = writer.Compact();
        Assert.True(merged > 1, $"Expected multiple segments merged, got {merged}");

        // Verify only one segment remains
        var finalSegFiles = System.IO.Directory.GetFiles(SubDir("compact_sd"), "*.seg");
        Assert.Single(finalSegFiles);

        // Verify we can search the remaining documents
        var finalInfo = Rowles.LeanCorpus.Index.Segment.SegmentInfo.ReadFrom(finalSegFiles[0]);
        Assert.Equal(6, finalInfo.LiveDocCount);
        using var reader = new Rowles.LeanCorpus.Index.Segment.SegmentReader(dir, finalInfo);
        Assert.Equal(6, reader.MaxDoc);
        using var searcher = new IndexSearcher(dir);
        Assert.Equal(["doc-10", "doc-11", "doc-12", "doc-7", "doc-8", "doc-9"], searcher.Stored(new MatchAllDocsQuery(), "id"));
    }
    /// <summary>
    /// Verifies that soft-deleted documents still within the retention window
    /// are preserved during Compact rather than being physically dropped.
    /// </summary>
    [Fact(DisplayName = "Compact preserves soft-deletes within retention window")]
    public void Compact_PreservesSoftDeletes_WithinRetentionWindow()
    {
        var dir = new MMapDirectory(SubDir("compact_sd_retain"));
        var config = new IndexWriterConfig
        {
            MaxBufferedDocs = 3,               // flush every 3 docs
            SoftDeletesEnabled = true,
            SoftDeleteRetentionSeconds = 3600, // One hour, well beyond the test duration.
            MergePolicy = NoMergePolicy.Instance
        };

        using var writer = new IndexWriter(dir, config);

        // Index 9 documents to create 3 segments
        for (int i = 1; i <= 9; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("id", $"doc-{i}"));
            doc.Add(new TextField("body", $"content number {i}"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        // Soft-delete documents 1-3 (first segment loses all its docs)
        for (int i = 1; i <= 3; i++)
            writer.SoftDeleteDocuments(new Rowles.LeanCorpus.Search.Queries.TermQuery("id", $"doc-{i}"));
        writer.Commit();

        var retainedSourceSegments = writer.GetNrtSegments();
        Assert.Equal(6, retainedSourceSegments.Sum(static segment => segment.LiveDocCount));
        Assert.Equal(1, retainedSourceSegments.Count(static segment => segment.EarliestSoftDeleteTimestamp.HasValue));

        // Compact before the retention window expires.
        int merged = writer.Compact();
        Assert.True(merged > 1, $"Expected multiple segments merged, got {merged}");

        // Verify only one segment remains
        var finalSegFiles = System.IO.Directory.GetFiles(SubDir("compact_sd_retain"), "*.seg");
        Assert.Single(finalSegFiles);

        // All 9 documents remain physically present for retention, while the three
        // soft-deleted documents must remain hidden from searches after the merge.
        using var reader = new Rowles.LeanCorpus.Index.Segment.SegmentReader(dir,
            Rowles.LeanCorpus.Index.Segment.SegmentInfo.ReadFrom(finalSegFiles[0]));
        Assert.Equal(9, reader.MaxDoc);
        Assert.Equal(6, Enumerable.Range(0, reader.MaxDoc).Count(reader.IsLive));

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(["doc-4", "doc-5", "doc-6", "doc-7", "doc-8", "doc-9"], searcher.Stored(new MatchAllDocsQuery(), "id"));
        Assert.Equal(
            Enumerable.Range(1, 9).Select(static i => $"doc-{i}"),
            Enumerable.Range(0, reader.MaxDoc).Select(document => reader.GetStoredFields(document)["id"][0]).Order(StringComparer.Ordinal));
    }

    [Fact(DisplayName = "NRT Searcher: Retains Its Captured Deletion Generation")]
    public void GetNrtSegments_SearcherRetainsCapturedDeletionState()
    {
        string path = System.IO.Path.Combine(_fixture.Path, "nrt_reader_identity");
        TestDirectoryFixture.TryDeleteDirectory(path);
        System.IO.Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MaxBufferedDocs = 100,
            MergeThreshold = 100,
            UseCompoundFile = false,
        });

        foreach (string id in new[] { "first", "second", "third" })
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", id));
            document.Add(new TextField("body", id));
            writer.AddDocument(document);
        }
        writer.Commit();

        writer.DeleteDocuments(new Rowles.LeanCorpus.Search.Queries.TermQuery("id", "first"));
        writer.Commit();
        var oldSegments = writer.GetNrtSegments();
        using var oldSearcher = new Rowles.LeanCorpus.Search.Searcher.IndexSearcher(directory, oldSegments);

        writer.DeleteDocuments(new Rowles.LeanCorpus.Search.Queries.TermQuery("id", "second"));
        writer.Commit();

        Assert.Equal(0, oldSearcher.Search(
            new Rowles.LeanCorpus.Search.Queries.TermQuery("id", "first"), 10,
            TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, oldSearcher.Search(
            new Rowles.LeanCorpus.Search.Queries.TermQuery("id", "second"), 10,
            TestContext.Current.CancellationToken).TotalHits);

        using var currentSearcher = new Rowles.LeanCorpus.Search.Searcher.IndexSearcher(
            directory, writer.GetNrtSegments());
        Assert.Equal(0, currentSearcher.Search(
            new Rowles.LeanCorpus.Search.Queries.TermQuery("id", "second"), 10,
            TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "NRT Segments: Returns Deep Mutable Copies")]
    public void GetNrtSegments_ReturnsDeepMutableCopies()
    {
        string path = System.IO.Path.Combine(_fixture.Path, "nrt_segment_copies");
        TestDirectoryFixture.TryDeleteDirectory(path);
        System.IO.Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MaxBufferedDocs = 100,
            MergeThreshold = 100,
            UseCompoundFile = false,
        });
        var document = new LeanDocument();
        document.Add(new StringField("id", "copy"));
        document.Add(new TextField("body", "copy test"));
        writer.AddDocument(document);
        writer.Commit();

        SegmentInfo copied = Assert.Single(writer.GetNrtSegments());
        int liveDocCount = copied.LiveDocCount;
        var codecBytes = new Dictionary<string, long>(copied.CodecBytes, StringComparer.Ordinal);
        string[] fieldNames = [.. copied.FieldNames];
        copied.LiveDocCount = 0;
        copied.DelGeneration = 777;
        copied.CodecBytes.Clear();
        copied.FieldNames.Clear();
        copied.VectorFields.Add(new Rowles.LeanCorpus.Index.Segment.VectorFieldInfo
        {
            FieldName = "caller-mutation",
            Dimension = 1
        });
        copied.SpatialFields.Add(new Rowles.LeanCorpus.Index.Segment.SpatialFieldInfo
        {
            FieldName = "caller-mutation",
            Kind = Rowles.LeanCorpus.Index.Segment.SpatialFieldKind.GeoPoint
        });

        SegmentInfo fresh = Assert.Single(writer.GetNrtSegments());
        Assert.Equal(liveDocCount, fresh.LiveDocCount);
        Assert.Null(fresh.DelGeneration);
        Assert.Equal(codecBytes.OrderBy(static pair => pair.Key), fresh.CodecBytes.OrderBy(static pair => pair.Key));
        Assert.Equal(fieldNames, fresh.FieldNames);
        Assert.Empty(fresh.VectorFields);
        Assert.Empty(fresh.SpatialFields);
    }

    /// <summary>
    /// Verifies that Compact is a no-op when there is only one segment.
    /// </summary>
    [Fact(DisplayName = "Compact returns zero when only one segment exists")]
    public void Compact_ReturnsZero_WhenSingleSegment()
    {
        var dir = new MMapDirectory(SubDir("compact_one"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 10 };

        using var writer = new IndexWriter(dir, config);

        for (int i = 1; i <= 3; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"doc {i}"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        string[] files = Files();

        Assert.Equal(0, writer.Compact());

        Assert.Equal(files, Files());

        string[] Files() => [.. System.IO.Directory.GetFiles(SubDir("compact_one")).Order(StringComparer.Ordinal)
            .Select(static file => $"{file} {new FileInfo(file).LastWriteTimeUtc.Ticks}")];
    }

    /// <summary>
    /// Verifies that segments held by an active snapshot are excluded from Compact
    /// and only unprotected segments are merged. After the snapshot is released,
    /// a second Compact merges the remaining segments.
    /// </summary>
    [Fact(DisplayName = "Compact excludes snapshot-protected segments")]
    public void Compact_ExcludesSnapshotProtectedSegments()
    {
        var dir = new MMapDirectory(SubDir("compact_snapshot"));
        var config = new IndexWriterConfig
        {
            MaxBufferedDocs = 3,    // flush every 3 docs
            MergeThreshold = 10     // keep tiered merge from interfering
        };

        using var writer = new IndexWriter(dir, config);

        // Create 2 segments by indexing 6 documents
        for (int i = 1; i <= 6; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"doc {i}"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        var initialSegs = System.IO.Directory.GetFiles(SubDir("compact_snapshot"), "*.seg");
        Assert.True(initialSegs.Length >= 2, $"Expected at least 2 segments, got {initialSegs.Length}");

        // Hold a snapshot to protect both segments.
        var snapshot = writer.CreateSnapshot();

        // Compact should be a no-op because all segments are protected
        int merged = writer.Compact();
        Assert.Equal(0, merged);

        // Release the snapshot to remove protection from both segments.
        writer.ReleaseSnapshot(snapshot);

        // Now Compact should merge everything into one segment
        merged = writer.Compact();
        Assert.True(merged > 1, $"Expected multiple segments merged, got {merged}");

        var finalSegs = System.IO.Directory.GetFiles(SubDir("compact_snapshot"), "*.seg");
        Assert.Single(finalSegs);
    }


    /// <summary>
    /// Verifies that ForceMerge drops segments holding only deleted documents and the index stays usable.
    /// Segments are created by explicit commit after each batch, which ensures the
    /// term dictionary is fully written before deletes are applied.
    /// </summary>
    [Fact(DisplayName = "ForceMerge drops segments when all docs are dead")]
    public void ForceMerge_DropsSegments_WhenAllDocsDead()
    {
        var dir = new MMapDirectory(SubDir("fm_preserve"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 100, MergePolicy = NoMergePolicy.Instance };

        using var writer = new IndexWriter(dir, config);

        // Create 3 segments explicitly: commit after each batch
        for (int batch = 0; batch < 3; batch++)
        {
            for (int i = 1; i <= 3; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new StringField("id", $"batch{batch}-doc{i}"));
                doc.Add(new TextField("body", $"content {batch * 3 + i}"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        var initialSegs = System.IO.Directory.GetFiles(SubDir("fm_preserve"), "*.seg");
        Assert.True(initialSegs.Length >= 3, $"Expected at least 3 segments, got {initialSegs.Length}");

        // Hard-delete all documents by body field
        for (int batch = 0; batch < 3; batch++)
            for (int i = 1; i <= 3; i++)
                writer.DeleteDocuments(new Rowles.LeanCorpus.Search.Queries.TermQuery("id", $"batch{batch}-doc{i}"));
        writer.Commit();
        // Verify deletes took effect
        Assert.All(writer.CommittedSegments, s => Assert.Equal(0, s.LiveDocCount));

        Assert.Equal(3, writer.ForceMerge(1));
        Assert.Empty(writer.CommittedSegments);
        Assert.Empty(System.IO.Directory.GetFiles(SubDir("fm_preserve"), "*.seg"));

        var replacement = new LeanDocument();
        replacement.Add(new StringField("id", "after"));
        writer.AddDocument(replacement);
        writer.Commit();
        using var searcher = new IndexSearcher(new MMapDirectory(SubDir("fm_preserve")));
        Assert.Equal(1, searcher.Search(new Rowles.LeanCorpus.Search.Queries.MatchAllDocsQuery(), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies that Compact drops segments holding only deleted documents and the index stays usable.
    /// </summary>
    [Fact(DisplayName = "Compact drops segments when all docs are dead")]
    public void Compact_DropsSegments_WhenAllDocsDead()
    {
        var dir = new MMapDirectory(SubDir("compact_preserve"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 100, MergePolicy = NoMergePolicy.Instance };

        using var writer = new IndexWriter(dir, config);

        // Create 3 segments explicitly
        for (int batch = 0; batch < 3; batch++)
        {
            for (int i = 1; i <= 3; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new StringField("id", $"batch{batch}-doc{i}"));
                doc.Add(new TextField("body", $"content {batch * 3 + i}"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        var initialSegs = System.IO.Directory.GetFiles(SubDir("compact_preserve"), "*.seg");
        Assert.True(initialSegs.Length >= 3, $"Expected at least 3 segments, got {initialSegs.Length}");

        // Hard-delete all documents
        for (int batch = 0; batch < 3; batch++)
            for (int i = 1; i <= 3; i++)
                writer.DeleteDocuments(new Rowles.LeanCorpus.Search.Queries.TermQuery("id", $"batch{batch}-doc{i}"));
        writer.Commit();

        Assert.All(writer.CommittedSegments, s => Assert.Equal(0, s.LiveDocCount));

        Assert.Equal(3, writer.Compact());
        Assert.Empty(writer.CommittedSegments);
        Assert.Empty(System.IO.Directory.GetFiles(SubDir("compact_preserve"), "*.seg"));

        var replacement = new LeanDocument();
        replacement.Add(new StringField("id", "after"));
        writer.AddDocument(replacement);
        writer.Commit();
        using var searcher = new IndexSearcher(new MMapDirectory(SubDir("compact_preserve")));
        Assert.Equal(1, searcher.Search(new Rowles.LeanCorpus.Search.Queries.MatchAllDocsQuery(), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies that many detached threshold flushes produce correct search results
    /// with no document loss or duplication.
    /// </summary>
    [Fact(DisplayName = "Detached flush: Many threshold flushes preserve all documents")]
    public void DetachedFlush_ManyThresholdFlushes_PreservesAllDocuments()
    {
        var dir = new MMapDirectory(SubDir("detached_flush_many"));
        var config = new IndexWriterConfig
        {
            IndexingConcurrency = 2,
            RamBufferSizeMB = 2.0,         // Forces frequent threshold flushes above retained baselines.
            RamPerThreadHardLimitMB = 1.0
        };
        using var writer = new IndexWriter(dir, config);

        int docCount = 2000;
        for (int i = 0; i < docCount; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("id", $"{i:D4}"));
            doc.Add(new TextField("body",
                $"Document number {i} with some padding text here. {new string('x', 100)}"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        // Threshold flushes should produce multiple segments.
        var segFiles = System.IO.Directory.GetFiles(SubDir("detached_flush_many"), "*.seg");
        Assert.True(segFiles.Length > 1,
            $"Expected multiple segments from threshold flushes, got {segFiles.Length}");

        // Search for specific documents to verify no loss
        using var searcher = new IndexSearcher(dir);

        var results = searcher.Search(new TermQuery("body", "500"), 10, TestContext.Current.CancellationToken);
        Assert.Equal("0500", searcher.GetStoredFields(Assert.Single(results.ScoreDocs).DocId)["id"][0]);
        Assert.Equal(Enumerable.Range(0, docCount).Select(static i => $"{i:D4}"), searcher.Stored(new MatchAllDocsQuery(), "id"));
    }

    /// <summary>
    /// Two threads adding documents with tight RAM limits to force frequent
    /// threshold flushes, while a third thread periodically commits.
    /// Verifies no document loss or duplication across commits.
    /// </summary>
    [Fact(DisplayName = "Detached flush: Threshold flushes between commits lose nothing")]
    public void DetachedFlush_FlushesBetweenCommits_NoDocumentLoss()
    {
        var dir = new MMapDirectory(SubDir("detached_concurrent"));
        var config = new IndexWriterConfig
        {
            IndexingConcurrency = 2,
            RamBufferSizeMB = 2.0,
            RamPerThreadHardLimitMB = 1.0,
            DurableCommits = false
        };
        using var writer = new IndexWriter(dir, config);

        // Add documents in batches, committing between batches.
        // The tight RAM limits force threshold flushes during each batch.
        int batchCount = 10;
        int docsPerBatch = 200;
        for (int batch = 0; batch < batchCount; batch++)
        {
            for (int i = 0; i < docsPerBatch; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new StringField("id", $"{batch}-{i:D3}"));
                doc.Add(new TextField("body",
                    $"batch{batch} doc{i} {new string('x', 80)}"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        // Verify total document count
        using var searcher = new IndexSearcher(dir);
        Assert.Equal(
            Enumerable.Range(0, batchCount * docsPerBatch).Select(i => $"{i / docsPerBatch}-{i % docsPerBatch:D3}"),
            searcher.Stored(new MatchAllDocsQuery(), "id"));

        // Verify documents from first and last batches are searchable
        var first = searcher.Search(new TermQuery("body", "batch0"), docsPerBatch + 10, TestContext.Current.CancellationToken);
        var last = searcher.Search(new TermQuery("body", "batch9"), docsPerBatch + 10, TestContext.Current.CancellationToken);
        Assert.Equal(docsPerBatch, first.TotalHits);
        Assert.Equal(docsPerBatch, last.TotalHits);
    }

    /// <summary>
    /// Takes a snapshot while documents are being added with tight RAM limits
    /// (forcing threshold flushes). The snapshot must be internally consistent.
    /// </summary>
    [Fact(DisplayName = "Detached flush: Snapshot during active threshold flushes is consistent")]
    public void DetachedFlush_SnapshotDuringFlush_Consistent()
    {
        var dir = new MMapDirectory(SubDir("detached_snapshot"));
        var config = new IndexWriterConfig
        {
            IndexingConcurrency = 2,
            RamBufferSizeMB = 2.0,
            RamPerThreadHardLimitMB = 1.0,
            DurableCommits = false
        };
        using var writer = new IndexWriter(dir, config);

        // Add initial batch and commit so snapshot has a baseline
        for (int i = 0; i < 500; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"initial doc {i} {new string('x', 80)}"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        // Start adding more documents while taking snapshots
        var snapshot = writer.CreateSnapshot();

        for (int i = 0; i < 500; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"later doc {i} {new string('x', 80)}"));
            writer.AddDocument(doc);
        }

        // Snapshot should reflect committed state at creation time
        using var snapshotSearcher = new IndexSearcher(dir, snapshot.Segments);
        var initial = snapshotSearcher.Search(new TermQuery("body", "initial"), 1000, TestContext.Current.CancellationToken);
        var later = snapshotSearcher.Search(new TermQuery("body", "later"), 1000, TestContext.Current.CancellationToken);
        Assert.Equal(500, initial.TotalHits);
        Assert.Equal(0, later.TotalHits); // Snapshot should not see later documents

        writer.Commit();

        // After commit, new searcher should see everything
        using var searcher = new IndexSearcher(dir);
        var all = searcher.Search(new MatchAllDocsQuery(), 1100, TestContext.Current.CancellationToken);
        Assert.Equal(1000, all.TotalHits);
    }

    /// <summary>
    /// Issues UpdateDocument (delete + add) while threshold flushes are in progress.
    /// The delete must apply to previously published segments without affecting
    /// documents added after the delete call.
    /// </summary>
    [Fact(DisplayName = "Detached flush: UpdateDocument during active threshold flushes")]
    public void DetachedFlush_UpdateDocumentDuringFlush_Correct()
    {
        var dir = new MMapDirectory(SubDir("detached_update"));
        var config = new IndexWriterConfig
        {
            IndexingConcurrency = 2,
            RamBufferSizeMB = 2.0,
            RamPerThreadHardLimitMB = 1.0,
            DurableCommits = false
        };
        using var writer = new IndexWriter(dir, config);

        // Add documents with StringField IDs for exact-match lookup
        for (int i = 0; i < 500; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("id", $"target-{i}", stored: true));
            doc.Add(new TextField("body", $"target doc {i} {new string('x', 80)}"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        // Delete first 100 via UpdateDocument and add replacements
        for (int i = 0; i < 100; i++)
        {
            var replacement = new LeanDocument();
            replacement.Add(new StringField("id", $"replacement-{i}", stored: true));
            replacement.Add(new TextField("body", $"replacement doc {i} {new string('x', 80)}"));
            writer.UpdateDocument("id", $"target-{i}", replacement);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(
            Enumerable.Range(100, 400).Select(static i => $"target-{i}")
                .Concat(Enumerable.Range(0, 100).Select(static i => $"replacement-{i}")).Order(StringComparer.Ordinal),
            searcher.Stored(new MatchAllDocsQuery(), "id"));

        // Originals that were not deleted should still be there
        var remaining = searcher.Search(new TermQuery("body", "target"), 500, TestContext.Current.CancellationToken);
        Assert.Equal(400, remaining.TotalHits);

        // Replacements should be searchable
        var repl = searcher.Search(new TermQuery("body", "replacement"), 200, TestContext.Current.CancellationToken);
        Assert.Equal(100, repl.TotalHits);
    }

    /// <summary>
    /// Rollback after documents have been flushed via threshold detach.
    /// The writer must remain usable afterward.
    /// </summary>
    [Fact(DisplayName = "Detached flush: Rollback without a prepared commit keeps every document")]
    public void DetachedFlush_RollbackWithoutPreparedCommit_KeepsDocuments()
    {
        var dir = new MMapDirectory(SubDir("detached_rollback"));
        var config = new IndexWriterConfig
        {
            IndexingConcurrency = 2,
            RamBufferSizeMB = 2.0,
            RamPerThreadHardLimitMB = 1.0,
            DurableCommits = false
        };
        using var writer = new IndexWriter(dir, config);

        // Add documents to force threshold flushes
        for (int i = 0; i < 500; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"flushable doc {i} {new string('x', 80)}"));
            writer.AddDocument(doc);
        }

        // It only abandons a prepared commit, and there is none.
        writer.Rollback();

        for (int i = 0; i < 100; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"postrollback doc {i}"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var postRollback = searcher.Search(new TermQuery("body", "postrollback"), 200, TestContext.Current.CancellationToken);
        Assert.Equal(100, postRollback.TotalHits);
        Assert.Equal(600, searcher.Search(new MatchAllDocsQuery(), 1_000, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Dispose after commit does not throw and releases the write lock.
    /// </summary>
    [Fact(DisplayName = "Detached flush: Dispose after threshold flushes releases resources")]
    public void DetachedFlush_DisposeAfterFlushes_ReleasesResources()
    {
        var subDirPath = SubDir("detached_dispose");
        var dir = new MMapDirectory(subDirPath);
        var config = new IndexWriterConfig
        {
            IndexingConcurrency = 2,
            RamBufferSizeMB = 2.0,
            RamPerThreadHardLimitMB = 1.0,
            DurableCommits = false
        };
        using (var writer = new IndexWriter(dir, config))
        {
            for (int i = 0; i < 500; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new StringField("id", $"{i:D3}"));
                doc.Add(new TextField("body", $"Disposable doc {i} {new string('x', 80)}"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        } // Dispose

        // Verify write lock is released
        var lockPath = System.IO.Path.Combine(subDirPath, "write.lock");
        Assert.False(System.IO.File.Exists(lockPath), "Write lock should be released after Dispose");

        // Verify documents survive reopen
        using var reopenDir = new MMapDirectory(subDirPath);
        using var searcher = new IndexSearcher(reopenDir);
        Assert.Equal(Enumerable.Range(0, 500).Select(static i => $"{i:D3}"), searcher.Stored(new MatchAllDocsQuery(), "id"));
    }
}
