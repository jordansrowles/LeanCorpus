using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Correctness tests for delete + merge interaction:
/// verifies that deleted documents are properly excluded after segment merges.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MergeCorrectnessTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public MergeCorrectnessTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact(DisplayName = "Delete In Multiple Segments: Then Merge All Deleted Docs Gone")]
    public void DeleteInMultipleSegments_ThenMerge_AllDeletedDocsGone()
    {
        using var dir = new MMapDirectory(SubDir("merge_multi_delete"));
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 1, MergePolicy = NoMergePolicy.Instance }))
        {
            for (int i = 0; i < 12; i++)
                writer.AddDocument(MakeDoc($"doc{i}", "common content here"));
            writer.Commit();
            Assert.Equal(12, writer.CommittedSegments.Count);

            writer.DeleteDocuments(new TermQuery("id", "doc3"));
            writer.DeleteDocuments(new TermQuery("id", "doc7"));
            writer.ForceMerge(1);

            var merged = Assert.Single(writer.CommittedSegments);
            Assert.Equal((10, 10), (merged.DocCount, merged.LiveDocCount));
        }

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(10, Hits(new TermQuery("body", "common")));
        for (int i = 0; i < 12; i++)
            Assert.Equal(i is 3 or 7 ? 0 : 1, Hits(new TermQuery("id", $"doc{i}")));

        int Hits(Query query) => searcher.Search(query, 20, TestContext.Current.CancellationToken).TotalHits;
    }

    [Theory(DisplayName = "Merge: Every document keeps its own stored fields, also after deletions and in a sorted index")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Merge_KeepsStoredFieldsWithTheirDocuments(bool sorted, bool deletes)
    {
        const int perSegment = 320;
        using var dir = new MMapDirectory(SubDir($"merge_stored_{sorted}_{deletes}"));
        var config = new IndexWriterConfig { MaxBufferedDocs = perSegment, MergePolicy = NoMergePolicy.Instance };
        if (sorted)
            config.IndexSort = new IndexSort(SortField.Numeric("rank"));
        var kept = new List<string>();
        using (var writer = new IndexWriter(dir, config))
        {
            for (int i = 0; i < perSegment * 2; i++)
            {
                // Sorting takes eight documents of the second segment, then eight of the first, and so on. So a document
                // is often followed by one of the other segment that has the next number.
                int segment = i / perSegment;
                var document = MakeDoc($"doc{i}", $"body of {i}");
                document.Add(new NumericField("rank", (((i % perSegment) / 8) * 2) + 1 - segment));
                writer.AddDocument(document);
            }

            writer.Commit();
            Assert.Equal(2, writer.CommittedSegments.Count);
            for (int i = 0; i < perSegment * 2; i++)
            {
                if (deletes && i % 45 == 20)
                    writer.DeleteDocuments(new TermQuery("id", $"doc{i}"));
                else
                    kept.Add($"doc{i}");
            }

            writer.ForceMerge(1);
            Assert.Equal(kept.Count, Assert.Single(writer.CommittedSegments).DocCount);
        }

        using var searcher = new IndexSearcher(dir);
        foreach (string id in kept)
        {
            var hit = Assert.Single(searcher.Search(new TermQuery("id", id), 2, TestContext.Current.CancellationToken).ScoreDocs);
            var stored = searcher.GetStoredFields(hit.DocId);
            Assert.Equal((id, $"body of {id[3..]}"), (stored["id"][0], stored["body"][0]));
        }
    }

    [Theory(DisplayName = "Merge: The segments of a writer number their stored fields the same way, so that blocks can be copied")]
    [InlineData(4)]
    [InlineData(400)]
    public void Segments_NumberStoredFieldsTheSameWay(int optionalFields)
    {
        using var dir = new MMapDirectory(SubDir($"merge_numbering_{optionalFields}"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 50, MergePolicy = NoMergePolicy.Instance, UseCompoundFile = false });
        for (int i = 0; i < 1_000; i++)
        {
            var document = new LeanDocument();
            // Each document lacks most of the fields, so the segments meet them in different orders.
            document.Add(new StringField($"optional{i * 7 % optionalFields}", $"value{i}", stored: true));
            document.Add(new StringField("id", $"doc{i}", stored: true));
            writer.AddDocument(document);
        }

        writer.Commit();
        string[][] names = [.. writer.CommittedSegments.OrderBy(static segment => int.Parse(segment.SegmentId[4..], System.Globalization.CultureInfo.InvariantCulture)).Select(segment =>
        {
            string path = Path.Combine(dir.DirectoryPath, segment.SegmentId);
            using var reader = Rowles.LeanCorpus.Codecs.StoredFields.StoredFieldsReader.Open(path + ".fdt", path + ".fdx");
            return reader.FieldNames.ToArray();
        })];
        Assert.Equal(20, names.Length);
        string[] longest = names.MaxBy(static table => table.Length)!;
        foreach (string[] table in names)
        {
            // Only so many names are shared, because each segment stores them all.
            int shared = Math.Min(table.Length, StoredFieldNumbering.MaxNames);
            Assert.Equal(longest[..shared], table[..shared]);
            Assert.InRange(table.Length, 2, StoredFieldNumbering.MaxNames + 51);
        }

        writer.ForceMerge(1);
        using var searcher = new IndexSearcher(dir);
        for (int i = 0; i < 1_000; i += 37)
        {
            var hit = Assert.Single(searcher.Search(new TermQuery("id", $"doc{i}"), 2, TestContext.Current.CancellationToken).ScoreDocs);
            Assert.Equal($"value{i}", searcher.GetStoredFields(hit.DocId)[$"optional{i * 7 % optionalFields}"][0]);
        }
    }

    /// <summary>
    /// Verifies the Delete All Docs In One Group: After Merge Only Kept Docs Remain scenario.
    /// </summary>
    [Fact(DisplayName = "Delete All Docs In One Group: After Merge Only Kept Docs Remain")]
    public void DeleteAllDocsInOneGroup_AfterMerge_OnlyKeptDocsRemain()
    {
        using var dir = new MMapDirectory(SubDir("merge_all_deleted"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 1 };

        using (var writer = new IndexWriter(dir, config))
        {
            // Create 6 disposable docs and 6 keeper docs (interleaved, 12 segments)
            for (int i = 0; i < 12; i++)
            {
                var doc = new LeanDocument();
                bool disposable = i < 6;
                doc.Add(new TextField("group", disposable ? "disposable" : "keeper"));
                doc.Add(new TextField("body", "content here"));
                writer.AddDocument(doc);
            }
            writer.Commit();
            _output.WriteLine("Committed 12 single-doc segments (6 disposable, 6 keeper)");

            // Delete ALL disposable docs
            writer.DeleteDocuments(new TermQuery("group", "disposable"));
            writer.Commit();
            _output.WriteLine("Deleted all 'disposable' docs, merge should be triggered");

            // Commit intentionally does not wait for background merges (ADR007).
            // This test needs a completed merge before asserting physical reclamation.
            writer.ForceMerge(1);
        }

        // Assert: only keeper docs survive
        using var searcher = new IndexSearcher(dir);
        var keeperResults = searcher.Search(new TermQuery("group", "keeper"), 10, TestContext.Current.CancellationToken);
        var disposableResults = searcher.Search(new TermQuery("group", "disposable"), 10, TestContext.Current.CancellationToken);

        _output.WriteLine($"After merge: keeper={keeperResults.TotalHits}, disposable={disposableResults.TotalHits}");
        Assert.Equal(6, keeperResults.TotalHits);
        SegmentReader merged = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal((6, 6), (merged.MaxDoc, searcher.Stats.TotalDocCount));
        Assert.DoesNotContain(merged.GetAllTermsForField("group\0"), static entry => entry.Term.EndsWith("disposable", StringComparison.Ordinal));
        Assert.Equal(0, disposableResults.TotalHits);
    }

    [Fact(DisplayName = "Background merge does not publish a document deleted while it is running")]
    public void BackgroundMerge_DoesNotResurrectDeleteCommittedDuringMerge()
    {
        using var dir = new MMapDirectory(SubDir("background_merge_delete_race"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            MaxBufferedDocs = 12,
            MergePolicy = new TieredMergePolicy(2),
            MaxConcurrentMerges = 1
        });
        int merges = 0;
        using var hooks = new WriterTestHooks(writer);
        hooks.MergeCheckpoint = stage =>
        {
            // The merge has already copied the document when its deletion is committed.
            if (stage != "stored" || Interlocked.Increment(ref merges) != 1)
                return;
            writer.DeleteDocuments(new TermQuery("id", "doc-0"));
            writer.Commit();
        };

        for (int i = 0; i < 24; i++)
            writer.AddDocument(MakeDoc($"doc-{i}", "payload"));
        writer.Commit();
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        writer.Commit();

        Assert.True(merges >= 1, "No merge ran.");
        Assert.Single(writer.CommittedSegments);
        using var searcher = new IndexSearcher(dir);
        Assert.Equal(0, searcher.Search(new TermQuery("id", "doc-0"), 1, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(23, searcher.Search(new TermQuery("body", "payload"), 24, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies the Delete And Commit: Stored Fields Surviving Docs Accessible scenario.
    /// </summary>
    [Fact(DisplayName = "Delete And Commit: Stored Fields Surviving Docs Accessible")]
    public void DeleteAndCommit_StoredFields_SurvivingDocsAccessible()
    {
        var dir = new MMapDirectory(SubDir("merge_storedfields"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 2 };

        using (var writer = new IndexWriter(dir, config))
        {
            for (int i = 0; i < 6; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("id", $"doc{i}"));
                doc.Add(new TextField("body", $"content for doc {i}"));
                writer.AddDocument(doc);
            }
            writer.Commit();

            // Delete doc1 and doc4
            writer.DeleteDocuments(new TermQuery("id", "doc1"));
            writer.DeleteDocuments(new TermQuery("id", "doc4"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(dir);

        // Verify surviving doc stored fields are accessible
        var doc0Results = searcher.Search(new TermQuery("id", "doc0"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, doc0Results.TotalHits);
        var stored = searcher.GetStoredFields(doc0Results.ScoreDocs[0].DocId);
        _output.WriteLine($"Stored fields for doc0: id={stored["id"][0]}");
        Assert.Equal("doc0", stored["id"][0]);

        // Verify deleted docs are truly gone
        Assert.Equal(0, searcher.Search(new TermQuery("id", "doc1"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("id", "doc4"), 10, TestContext.Current.CancellationToken).TotalHits);

        // Verify remaining docs
        foreach (var id in new[] { "doc0", "doc2", "doc3", "doc5" })
        {
            var r = searcher.Search(new TermQuery("id", id), 10, TestContext.Current.CancellationToken);
            _output.WriteLine($"  {id} → {r.TotalHits} hits");
            var fields = searcher.GetStoredFields(Assert.Single(r.ScoreDocs).DocId);
            Assert.Equal([id], fields["id"]);
            Assert.Equal([$"content for doc {id[3..]}"], fields["body"]);
        }
    }

    [Fact(DisplayName = "Merge failure marks writer as failed and gates future operations")]
    public void MergeFailure_MarksWriterFailed()
    {
        var dirPath = SubDir("merge_failure_gate");
        var dir = new MMapDirectory(dirPath);

        // MaxBufferedDocs=1 forces each doc into its own segment.
        // MergeThrottleSegments=1 triggers a synchronous-wait merge after the second doc.
        var config = new IndexWriterConfig { MaxBufferedDocs = 1, MergeThrottleSegments = 1, MergePolicy = new TieredMergePolicy(2) };

        using (var writer = new IndexWriter(dir, config))
        {
            // First doc creates segment
            writer.AddDocument(MakeDoc("doc-0", "hello world first"));
            writer.Commit();

            // Corrupt the first segment by deleting its .dic file so the merge fails.
            var seg0Dic = Path.Combine(dirPath, "seg_0.dic");
            Assert.True(File.Exists(seg0Dic), "Expected seg_0.dic to exist before corruption.");
            File.Delete(seg0Dic);

            // The configured throttle terminalises detached work and waits for
            // its merge before returning from the second admission.
            writer.AddDocument(MakeDoc("doc-1", "hello world second"));

            // Writer should now be marked as failed. The next indexing operation must throw.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                writer.AddDocument(MakeDoc("doc-2", "should be gated")));
            Assert.Contains("unusable", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static LeanDocument MakeDoc(string id, string body)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("body", body));
        doc.Add(new StringField("id", id));
        return doc;
    }

    private static string LargeBody(int number) =>
        $"document {number} " + string.Concat(Enumerable.Repeat("payload ", 8_192));
}
