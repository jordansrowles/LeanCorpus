using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Contains unit tests for Index Writer Reuse.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public class IndexWriterReuseTests
{
    /// <summary>
    /// Verifies the Multiple Flushes: Reuse Buffers Produce Correct Results scenario.
    /// </summary>
    [Fact(DisplayName = "Multiple Flushes: Each Batch Keeps Its Own Documents")]
    public void MultipleFlushes_EachBatchKeepsItsOwnDocuments()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests", "ll_reuse_");
        Directory.CreateDirectory(dir);

        try
        {
            var config = new IndexWriterConfig { MaxBufferedDocs = 5 };
            using (var writer = new IndexWriter(new MMapDirectory(dir), config))
            {
                // First batch — triggers flush at 5 docs
                for (int i = 0; i < 5; i++)
                {
                    var doc = new LeanDocument();
                    doc.Add(new TextField("body", $"batch one document {i}"));
                    writer.AddDocument(doc);
                }
                writer.Commit();

                // Second batch: nothing of the first may show in it
                for (int i = 0; i < 5; i++)
                {
                    var doc = new LeanDocument();
                    doc.Add(new TextField("body", $"batch two document {i}"));
                    writer.AddDocument(doc);
                }
                writer.Commit();
            }

            using var searcher = new IndexSearcher(new MMapDirectory(dir));
            var results1 = searcher.Search(new TermQuery("body", "one"), 10, TestContext.Current.CancellationToken);
            var results2 = searcher.Search(new TermQuery("body", "two"), 10, TestContext.Current.CancellationToken);

            Assert.Equal(5, results1.TotalHits);
            Assert.Equal(5, results2.TotalHits);
            foreach (var (results, batch) in new[] { (results1, "one"), (results2, "two") })
                Assert.Equal(Enumerable.Range(0, 5).Select(i => $"batch {batch} document {i}"), results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["body"][0]).Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// Verifies the Phrase Query: After Multiple Flushes Finds Correct Phrases scenario.
    /// </summary>
    [Fact(DisplayName = "Phrase Query: After Multiple Flushes Finds Correct Phrases")]
    public void PhraseQuery_AfterMultipleFlushes_FindsCorrectPhrases()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests", "ll_phrase_reuse_");
        Directory.CreateDirectory(dir);

        try
        {
            var config = new IndexWriterConfig { MaxBufferedDocs = 1, MergePolicy = NoMergePolicy.Instance };
            using (var writer = new IndexWriter(new MMapDirectory(dir), config))
            {
                var doc1 = new LeanDocument();
                doc1.Add(new TextField("body", "the quick brown fox"));
                writer.AddDocument(doc1);

                var doc2 = new LeanDocument();
                doc2.Add(new TextField("body", "quick brown rabbit"));
                writer.AddDocument(doc2);

                var doc3 = new LeanDocument();
                doc3.Add(new TextField("body", "slow brown fox"));
                writer.AddDocument(doc3);

                foreach (string wrong in new[] { "brown quick fox", "quick and then brown" })
                {
                    var document = new LeanDocument();
                    document.Add(new TextField("body", wrong));
                    writer.AddDocument(document);
                }

                writer.Commit();
            }

            using var searcher = new IndexSearcher(new MMapDirectory(dir));
            var results = searcher.Search(new PhraseQuery("body", ["quick", "brown"]), 10, TestContext.Current.CancellationToken);

            Assert.Equal(5, searcher.GetSegmentReaders().Count);
            Assert.Equal(["quick brown rabbit", "the quick brown fox"], results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["body"][0]).Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
