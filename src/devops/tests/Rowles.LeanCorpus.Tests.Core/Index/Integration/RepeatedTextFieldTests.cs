using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// A document may hold several values of one text field. Their positions carry on with a gap (ADR069), so every
/// combination of values can be indexed and a phrase only matches inside one value.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class RepeatedTextFieldTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int Gap = DocumentsWriterPerThread.RepeatedValuePositionGap;
    private static readonly string[] s_words = ["red", "apple", "pie", "go"];

    [Theory(DisplayName = "Repeated Text Fields: A word that comes earlier in a later value does not stop the writer")]
    [InlineData(1)]
    [InlineData(3)]
    public void WordEarlierInLaterValue_IsIndexed(int bufferedDocuments)
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { StoreTermVectors = true, MaxBufferedDocs = bufferedDocuments, MergePolicy = NoMergePolicy.Instance }))
        {
            for (int i = 0; i < 3; i++)
                writer.AddDocument(Document(i, "red apple", "", "the", "apple pie red"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        // In buffers of one, each document has the number of the one before it.
        Assert.Equal(3 / bufferedDocuments, searcher.GetSegmentReaders().Count);
        foreach (var reader in searcher.GetSegmentReaders())
        {
            for (int document = 0; document < reader.MaxDoc; document++)
            {
                List<TermVectorEntry> vectors = reader.GetTermVectors(document)!["body"];
                // Offsets stay relative to their own value. Values without words take no room.
                Assert.Equal(
                    [$"apple 1,{Gap + 2} 4,0 9,5", $"pie {Gap + 3} 6 9", $"red 0,{Gap + 4} 0,10 3,13"],
                    vectors.OrderBy(static entry => entry.Term, StringComparer.Ordinal).Select(static entry => $"{entry.Term} {Join(entry.Positions)} {Join(entry.StartOffsets)} {Join(entry.EndOffsets)}"));
            }
        }
        Assert.Equal(3, searcher.Search(new TermQuery("body", "apple"), 1, TestContext.Current.CancellationToken).TotalHits);
    }

    [Theory(DisplayName = "Repeated Text Fields: Random values give the answers of their words")]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void RandomValues_GiveTheAnswersOfTheirWords(int seed, bool sorted)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string[][] documents = Enumerable.Range(0, 300)
            .Select(_ => Enumerable.Range(0, random.Next(1, 5))
                .Select(_ => string.Join(' ', Enumerable.Range(0, random.Next(0, 5)).Select(_ => s_words[random.Next(s_words.Length)])))
                .ToArray())
            .ToArray();

        using var directory = NewDirectory();
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, StoreTermVectors = true, StorePayloads = true, MaxBufferedDocs = 40 };
        if (sorted)
            config.IndexSort = new IndexSort(new SortField(SortFieldType.Numeric, "order"));
        using (var writer = new IndexWriter(directory, config))
        {
            for (int i = 0; i < documents.Length; i++)
                writer.AddDocument(Document(i, documents[i]));
            writer.Commit();
            Check(directory, documents);
            writer.ForceMerge(1);
        }
        Check(directory, documents);
        var report = IndexValidator.Check(directory, new IndexCheckOptions { Deep = true });
        Assert.True(report.IsHealthy, string.Join('\n', report.Issues));
    }

    private static void Check(MMapDirectory directory, string[][] documents)
    {
        using var searcher = new IndexSearcher(directory);
        foreach (string first in s_words)
        {
            Assert.Equal(Matching(documents, value => value.Contains(first, StringComparer.Ordinal)), Search(searcher, new TermQuery("body", first)));
            foreach (string second in s_words)
            {
                Assert.Equal(
                    Matching(documents, value => value.Zip(value.Skip(1)).Contains((first, second))),
                    Search(searcher, new PhraseQuery("body", first, second)));
                // Four words at most, so ten positions reach everywhere in a value, but not into the next one.
                Assert.Equal(
                    Matching(documents, value => first == second
                        ? value.Count(word => word == first) >= 2
                        : value.Contains(first, StringComparer.Ordinal) && value.Contains(second, StringComparer.Ordinal)),
                    Search(searcher, new PhraseQuery("body", 10, first, second)));
            }
        }
    }

    private static int[] Matching(string[][] documents, Func<string[], bool> matches)
        => [.. Enumerable.Range(0, documents.Length).Where(i => documents[i].Any(value => matches(value.Split(' ', StringSplitOptions.RemoveEmptyEntries))))];

    private static int[] Search(IndexSearcher searcher, Query query)
        => [.. searcher.Search(query, 1_000, TestContext.Current.CancellationToken).ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], System.Globalization.CultureInfo.InvariantCulture)).Order()];

    private static LeanDocument Document(int id, params string[] values)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        document.Add(new NumericField("order", -id % 7));
        foreach (string value in values)
        {
            document.Add(new TextField("body", value, stored: true, boost: 1f, indexOptions: FieldIndexOptions.DocsAndFreqsAndPositionsAndOffsets));
            // Another field between the values has positions of its own.
            document.Add(new TextField("other", "apple go"));
        }
        return document;
    }

    private static string Join(int[]? values) => string.Join(',', values!);

    private MMapDirectory NewDirectory()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return new MMapDirectory(path);
    }
}
