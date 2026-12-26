using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Tests for <see cref="IndexWriter.AddIndexes"/>, which imports all segments
/// from a foreign directory into the current index.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class AddIndexesTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public AddIndexesTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
    }

    private string SubDir(string name)
    {
        var path = System.IO.Path.Combine(_fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Imports a single-segment index and verifies all documents are searchable.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Imports Single Segment With Text Fields")]
    public void AddIndexes_ImportsSingleSegment_WithTextFields()
    {
        var srcDir = new MMapDirectory(SubDir("add_single_src"));
        var tgtDir = new MMapDirectory(SubDir("add_single_tgt"));

        // Build source index.
        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 100; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"document number {i}"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        // Import into target.
        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        // Verify.
        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var all = searcher.Search(new MatchAllDocsQuery(), 200, TestContext.Current.CancellationToken);
        Assert.Equal(100, all.TotalHits);

        var results = searcher.Search(new TermQuery("body", "document"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(100, results.TotalHits);
        Assert.Equal(IndexDescription.OfOneSegment(srcDir), IndexDescription.OfOneSegment(tgtDir));
    }

    /// <summary>
    /// Imports multiple segments from a source index that was committed multiple times.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Imports Multiple Source Segments")]
    public void AddIndexes_ImportsMultipleSourceSegments()
    {
        var srcDir = new MMapDirectory(SubDir("add_multi_seg_src"));
        var tgtDir = new MMapDirectory(SubDir("add_multi_seg_tgt"));

        // Build source with multiple commits to create multiple segments.
        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig { MaxBufferedDocs = 10 }))
        {
            for (int i = 0; i < 50; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"batch1 doc {i}"));
                writer.AddDocument(doc);
            }
            writer.Commit();

            for (int i = 0; i < 30; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"batch2 doc {i}"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        // Import.
        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var all = searcher.Search(new MatchAllDocsQuery(), 200, TestContext.Current.CancellationToken);
        Assert.Equal(80, all.TotalHits);

        var batch1 = searcher.Search(new TermQuery("body", "batch1"), 100, TestContext.Current.CancellationToken);
        Assert.Equal(50, batch1.TotalHits);

        var batch2 = searcher.Search(new TermQuery("body", "batch2"), 100, TestContext.Current.CancellationToken);
        Assert.Equal(30, batch2.TotalHits);
    }

    /// <summary>
    /// Scores should be preserved across the import — docs with higher term frequency rank higher.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Scoring Is Preserved After Import")]
    public void AddIndexes_ScoringIsPreservedAfterImport()
    {
        var srcDir = new MMapDirectory(SubDir("add_score_src"));
        var tgtDir = new MMapDirectory(SubDir("add_score_tgt"));

        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig()))
        {
            var d0 = new LeanDocument();
            d0.Add(new TextField("body", "rare common"));
            writer.AddDocument(d0);

            var d1 = new LeanDocument();
            d1.Add(new TextField("body", "rare rare rare common"));
            writer.AddDocument(d1);

            var d2 = new LeanDocument();
            d2.Add(new TextField("body", "rare rare common"));
            writer.AddDocument(d2);

            writer.Commit();
        }

        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var results = searcher.Search(new TermQuery("body", "rare"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(3, results.TotalHits);

        // Three times the word, twice, once.
        Assert.Equal([1, 2, 0], results.ScoreDocs.Select(static hit => hit.DocId));
        using var source = new IndexSearcher(srcDir, new IndexSearcherConfig());
        Assert.Equal(source.Search(new TermQuery("body", "rare"), 10, TestContext.Current.CancellationToken).ScoreDocs, results.ScoreDocs);
    }

    /// <summary>
    /// Doc values (numeric via NumericField, sorted via StringField) survive the import.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: DocValues Survive Import")]
    public void AddIndexes_DocValuesSurviveImport()
    {
        var srcDir = new MMapDirectory(SubDir("add_dv_src"));
        var tgtDir = new MMapDirectory(SubDir("add_dv_tgt"));

        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 20; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"item {i}"));
                doc.Add(new NumericField("price", i * 1.5));
                doc.Add(new StringField("category", i % 3 == 0 ? "alpha" : "beta"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var all = searcher.Search(new MatchAllDocsQuery(), 50, TestContext.Current.CancellationToken);
        Assert.Equal(20, all.TotalHits);

        // Numeric range query proof that doc values and BKD survive.
        var priceResults = searcher.Search(new RangeQuery("price", 0.0, 5.0), 50, TestContext.Current.CancellationToken);
        Assert.Equal(4, priceResults.TotalHits); // prices 0, 1.5, 3.0, 4.5

        // Sorted doc values: aggregate on category.
        var catResults = searcher.Search(new TermQuery("category", "alpha"), 50, TestContext.Current.CancellationToken);
        Assert.Equal(7, catResults.TotalHits); // i % 3 == 0 for i=0,3,6,9,12,15,18 = 7 docs
        Assert.Equal(IndexDescription.OfOneSegment(srcDir), IndexDescription.OfOneSegment(tgtDir));
    }

    /// <summary>
    /// Stored fields survive the import.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Stored Fields Survive Import")]
    public void AddIndexes_StoredFieldsSurviveImport()
    {
        var srcDir = new MMapDirectory(SubDir("add_stored_src"));
        var tgtDir = new MMapDirectory(SubDir("add_stored_tgt"));

        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            doc.Add(new StoredField("payload", "secret-value-42"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var results = searcher.Search(new TermQuery("body", "hello"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);

        var stored = searcher.GetStoredFields(results.ScoreDocs[0].DocId);
        Assert.NotNull(stored);
        Assert.True(stored.TryGetValue("payload", out var values));
        Assert.Equal("secret-value-42", values[0]);
    }

    /// <summary>
    /// Deleted documents in the source are not imported.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Deleted Docs Are Excluded From Import")]
    public void AddIndexes_DeletedDocsExcludedFromImport()
    {
        var srcDir = new MMapDirectory(SubDir("add_del_src"));
        var tgtDir = new MMapDirectory(SubDir("add_del_tgt"));

        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 10; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"keep {i}"));
                doc.Add(new StringField("id", $"doc-{i}"));
                writer.AddDocument(doc);
            }
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("id", "doc-3"));
            writer.DeleteDocuments(new TermQuery("id", "doc-7"));
            writer.Commit();
        }

        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var results = searcher.Search(new TermQuery("body", "keep"), 20, TestContext.Current.CancellationToken);
        Assert.Equal(8, results.TotalHits);
        Assert.Equal([0, 1, 2, 4, 5, 6, 8, 9], results.ScoreDocs.OrderBy(static hit => hit.DocId)
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0]["doc-".Length..])));
    }

    [Fact(DisplayName = "AddIndexes: Missing Selected Deletion File Rejects Import And Preserves Target")]
    public void AddIndexes_MissingSelectedDeletionFile_RejectsImportAndPreservesTarget()
    {
        string sourcePath = SubDir("add_missing_del_src");
        string targetPath = SubDir("add_missing_del_tgt");
        var sourceDirectory = new MMapDirectory(sourcePath);
        var targetDirectory = new MMapDirectory(targetPath);

        using (var writer = new IndexWriter(sourceDirectory, new IndexWriterConfig()))
        {
            var retained = new LeanDocument();
            retained.Add(new TextField("body", "source retained"));
            writer.AddDocument(retained);

            var deleted = new LeanDocument();
            deleted.Add(new TextField("body", "source deleted"));
            writer.AddDocument(deleted);
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("body", "deleted"));
            writer.Commit();
        }

        var segmentInfo = IndexRecovery.RecoverLatestCommit(sourcePath, cleanupOrphans: false)!
            .SegmentInfos.Single();
        int deletionGeneration = segmentInfo.DelGeneration
            ?? throw new InvalidOperationException("The source deletion commit did not select a deletion generation.");
        string selectedDeletionPath = Path.Combine(
            sourcePath,
            $"{segmentInfo.SegmentId}_gen_{deletionGeneration}.del");
        Assert.True(File.Exists(selectedDeletionPath));
        File.Delete(selectedDeletionPath);

        using (var writer = new IndexWriter(targetDirectory, new IndexWriterConfig()))
        {
            var existing = new LeanDocument();
            existing.Add(new TextField("body", "target existing"));
            writer.AddDocument(existing);
            writer.Commit();
        }

        using (var writer = new IndexWriter(targetDirectory, new IndexWriterConfig()))
            Assert.Throws<InvalidDataException>(() => writer.AddIndexes(sourceDirectory));

        using var searcher = new IndexSearcher(targetDirectory);
        Assert.Equal(1, searcher.Count(new MatchAllDocsQuery()));
        Assert.Equal(1, searcher.Search(new TermQuery("body", "existing"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "retained"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Importing into a non-empty target merges correctly.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Merges Into Non-Empty Target")]
    public void AddIndexes_MergesIntoNonEmptyTarget()
    {
        var srcDir = new MMapDirectory(SubDir("add_merge_src"));
        var tgtDir = new MMapDirectory(SubDir("add_merge_tgt"));

        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "source document"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "target document"));
            writer.AddDocument(doc);
            writer.Commit();

            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var all = searcher.Search(new MatchAllDocsQuery(), 10, TestContext.Current.CancellationToken);
        Assert.Equal(2, all.TotalHits);

        var srcResults = searcher.Search(new TermQuery("body", "source"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, srcResults.TotalHits);

        var tgtResults = searcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, tgtResults.TotalHits);
    }

    /// <summary>
    /// Field lengths and norms from the source produce correct scoring in the target.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Field Length Norms Affect Scoring After Import")]
    public void AddIndexes_FieldLengthNormsAffectScoringAfterImport()
    {
        var srcDir = new MMapDirectory(SubDir("add_norms_src"));
        var tgtDir = new MMapDirectory(SubDir("add_norms_tgt"));

        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig()))
        {
            // Short doc — "rare" has higher weight.
            var shortDoc = new LeanDocument();
            shortDoc.Add(new TextField("body", "rare"));
            writer.AddDocument(shortDoc);

            // Long doc — "rare" has lower weight.
            var longDoc = new LeanDocument();
            longDoc.Add(new TextField("body", $"rare {new string('x', 200)}"));
            writer.AddDocument(longDoc);

            writer.Commit();
        }

        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var results = searcher.Search(new TermQuery("body", "rare"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(2, results.TotalHits);
        // The short doc should score higher than the long doc.
        Assert.True(results.ScoreDocs[0].Score > results.ScoreDocs[1].Score,
            "Short document should score higher than long document for the same term.");
    }

    /// <summary>
    /// Two separate source indexes imported sequentially both appear in the target.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Sequential Imports From Two Sources")]
    public void AddIndexes_SequentialImportsFromTwoSources()
    {
        var srcA = new MMapDirectory(SubDir("add_two_a_src"));
        var srcB = new MMapDirectory(SubDir("add_two_b_src"));
        var tgtDir = new MMapDirectory(SubDir("add_two_tgt"));

        using (var writer = new IndexWriter(srcA, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "alpha source"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        using (var writer = new IndexWriter(srcB, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "beta source"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcA);
            writer.AddIndexes(srcB);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var all = searcher.Search(new MatchAllDocsQuery(), 10, TestContext.Current.CancellationToken);
        Assert.Equal(2, all.TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "alpha"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "beta"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies that term positions survive the import (phrase queries still work).
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Phrase Queries Work After Import")]
    public void AddIndexes_PhraseQueriesWorkAfterImport()
    {
        var srcDir = new MMapDirectory(SubDir("add_phrase_src"));
        var tgtDir = new MMapDirectory(SubDir("add_phrase_tgt"));

        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "the quick brown fox jumps over the lazy dog"));
            writer.AddDocument(doc);
            foreach (string other in new[] { "fox brown quick", "quick one brown fox" })
                writer.AddDocument(SearchIndex.Document(new TextField("body", other)));
            writer.Commit();
        }

        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        searcher.AssertFinds(new PhraseQuery("body", "quick", "brown", "fox"), 0);
    }

    /// <summary>
    /// Importing 500 documents with doc values and then searching verifies correctness at scale.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: Large Import With DocValues Is Correct")]
    public void AddIndexes_LargeImportWithDocValues_IsCorrect()
    {
        var srcDir = new MMapDirectory(SubDir("add_large_src"));
        var tgtDir = new MMapDirectory(SubDir("add_large_tgt"));

        const int n = 500;
        using (var writer = new IndexWriter(srcDir, new IndexWriterConfig { MaxBufferedDocs = 100 }))
        {
            for (int i = 0; i < n; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"item {i}"));
                doc.Add(new NumericField("val", i));
                doc.Add(new StringField("kind", i % 2 == 0 ? "even" : "odd"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        using (var writer = new IndexWriter(tgtDir, new IndexWriterConfig()))
        {
            writer.AddIndexes(srcDir);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(tgtDir, new IndexSearcherConfig());
        var all = searcher.Search(new MatchAllDocsQuery(), n + 10, TestContext.Current.CancellationToken);
        Assert.Equal(n, all.TotalHits);

        // Verify a specific doc is findable via numeric range.
        var spotCheck = searcher.Search(new RangeQuery("val", 42.0, 42.0), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, spotCheck.TotalHits);

        // Doc values: range query should find docs 0-99.
        var rangeResults = searcher.Search(new RangeQuery("val", 0.0, 99.0), n, TestContext.Current.CancellationToken);
        Assert.Equal(100, rangeResults.TotalHits);

        // The same as if every document had been written at once.
        var whole = new MMapDirectory(SubDir("add_large_whole"));
        using (var writer = new IndexWriter(whole, new IndexWriterConfig()))
        {
            for (int i = 0; i < n; i++)
            {
                writer.AddDocument(SearchIndex.Document(
                    new TextField("body", $"item {i}"), new NumericField("val", i), new StringField("kind", i % 2 == 0 ? "even" : "odd")));
            }
            writer.Commit();
        }
        Assert.Equal(IndexDescription.OfOneSegment(whole), IndexDescription.OfOneSegment(tgtDir));
    }

    /// <summary>
    /// A rolled-back import leaves nothing behind that limits later documents or imports.
    /// </summary>
    [Fact(DisplayName = "AddIndexes: A rolled-back import does not keep its vector dimensions")]
    public void AddIndexes_RolledBack_ReleasesVectorDimensions()
    {
        var eight = new MMapDirectory(SubDir("add_rollback_eight"));
        var sixteen = new MMapDirectory(SubDir("add_rollback_sixteen"));
        var target = new MMapDirectory(SubDir("add_rollback_target"));
        WriteVectors(eight, ("v", 8));
        WriteVectors(sixteen, ("v", 16));

        using (var writer = new IndexWriter(target, new IndexWriterConfig()))
        {
            writer.AddDocument(VectorDocument(("kept", 4)));
            writer.Commit();

            writer.AddIndexes(eight);
            writer.PrepareCommit();
            writer.Rollback();
            writer.AddIndexes(sixteen);
            writer.Commit();
            Assert.Throws<ArgumentException>(() => writer.AddIndexes(eight));
            Assert.Throws<ArgumentException>(() => writer.AddDocument(VectorDocument(("kept", 5))));
        }

        using var searcher = new IndexSearcher(target);
        Assert.Equal(2, searcher.Count(new MatchAllDocsQuery()));
    }

    /// <summary>
    /// Documents and imports added after the prepare survive a rollback, and so do their dimensions.
    /// </summary>
    [Theory(DisplayName = "AddIndexes: A rollback keeps the vector dimensions still in use")]
    [InlineData(true)]
    [InlineData(false)]
    public void AddIndexes_RolledBack_KeepsDimensionsInUse(bool importAgain)
    {
        var eight = new MMapDirectory(SubDir("add_rollback_used_eight_" + importAgain));
        var sixteen = new MMapDirectory(SubDir("add_rollback_used_sixteen_" + importAgain));
        var target = new MMapDirectory(SubDir("add_rollback_used_target_" + importAgain));
        WriteVectors(eight, ("v", 8));
        WriteVectors(sixteen, ("v", 16));

        using (var writer = new IndexWriter(target, new IndexWriterConfig()))
        {
            writer.AddIndexes(eight);
            writer.PrepareCommit();
            if (importAgain)
                writer.AddIndexes(eight);
            else
                writer.AddDocument(VectorDocument(("v", 8)));
            writer.Rollback();

            Assert.Throws<ArgumentException>(() => writer.AddIndexes(sixteen));
            Assert.Throws<ArgumentException>(() => writer.AddDocument(VectorDocument(("v", 16))));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(target);
        Assert.Equal(1, searcher.Count(new MatchAllDocsQuery()));
    }

    /// <summary>A segment can be merged only once, so naming it twice is refused before anything is opened.</summary>
    [Fact(DisplayName = "Merging: A segment listed twice is refused")]
    public void Merge_SegmentListedTwice_IsRefused()
    {
        var directory = new MMapDirectory(SubDir("merge_twice"));
        WriteVectors(directory, ("v", 8));
        var segment = Assert.Single(IndexRecovery.RecoverLatestCommit(directory.DirectoryPath, cleanupOrphans: false)!.SegmentInfos);
        string[] before = [.. System.IO.Directory.GetFiles(directory.DirectoryPath).Order(StringComparer.Ordinal)];

        int ordinal = 50;
        var failure = Assert.Throws<ArgumentException>(() => new SegmentMerger(directory, new TieredMergePolicy(10)).MergeAll([segment, segment], ref ordinal));

        Assert.Contains(segment.SegmentId, failure.Message, StringComparison.Ordinal);
        Assert.Equal(50, ordinal);
        Assert.Equal(before, System.IO.Directory.GetFiles(directory.DirectoryPath).Order(StringComparer.Ordinal));
        Assert.Equal(0, directory.GetOwnedResourceSnapshot().Inputs);
    }

    private static void WriteVectors(MMapDirectory directory, params (string Field, int Dimension)[] fields)
    {
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(VectorDocument(fields));
        writer.Commit();
    }

    private static LeanDocument VectorDocument(params (string Field, int Dimension)[] fields)
    {
        var document = new LeanDocument();
        foreach (var (field, dimension) in fields)
            document.Add(new VectorField(field, new ReadOnlyMemory<float>([.. Enumerable.Range(1, dimension).Select(static i => (float)i)])));
        return document;
    }
}
