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
    private const int Gap = 100;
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

    [Theory(DisplayName = "Repeated Text Fields: The gap setting decides how much slop a phrase needs to match across values")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(255)]
    public void Gap_DecidesTheSlopAcrossValues(int gap)
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { RepeatedValuePositionGap = gap, MaxBufferedDocs = 1, MergePolicy = NoMergePolicy.Instance }))
        {
            // The gap comes before every value that follows one with words, also with an empty value between them.
            writer.AddDocument(Document(0, "red apple", "", "pie go"));
            writer.AddDocument(Document(1, "red", "apple pie", "go"));
            writer.Commit();
            writer.ForceMerge(1);
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(gap == 0 ? [0, 1] : [0], Search(searcher, new PhraseQuery("body", "red", "apple")));
        Assert.Equal(gap == 0 ? [0, 1] : [1], Search(searcher, new PhraseQuery("body", "apple", "pie")));
        Assert.Equal([0, 1], Search(searcher, new PhraseQuery("body", gap, "apple", "pie")));
        if (gap > 0)
            Assert.Equal([1], Search(searcher, new PhraseQuery("body", gap - 1, "apple", "pie")));
    }

    [Fact(DisplayName = "Repeated Text Fields: The gap can change between sessions and stays as written in a merge")]
    public void Gap_CanChangeForLaterDocuments()
    {
        using var directory = NewDirectory();
        for (int id = 0; id < 3; id++)
        {
            using var writer = new IndexWriter(directory, new IndexWriterConfig { RepeatedValuePositionGap = id * 5, MergePolicy = NoMergePolicy.Instance });
            writer.AddDocument(Document(id, "red", "apple"));
            writer.Commit();
            if (id == 2)
                writer.ForceMerge(1);
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal([0], Search(searcher, new PhraseQuery("body", 4, "red", "apple")));
        Assert.Equal([0, 1], Search(searcher, new PhraseQuery("body", 5, "red", "apple")));
        Assert.Equal([0, 1, 2], Search(searcher, new PhraseQuery("body", 10, "red", "apple")));
    }

    [Theory(DisplayName = "Repeated Text Fields: A gap outside 0 to 10,000 is refused before the writer opens")]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(10_000, true)]
    [InlineData(10_001, false)]
    public void Gap_IsValidated(int gap, bool accepted)
    {
        using var directory = NewDirectory();
        var config = new IndexWriterConfig { RepeatedValuePositionGap = gap };
        if (accepted)
        {
            using var writer = new IndexWriter(directory, config);
            writer.AddDocument(Document(0, "red", "apple", "pie"));
            writer.Commit();
        }
        else
        {
            Assert.Equal(nameof(IndexWriterConfig.RepeatedValuePositionGap), Assert.Throws<ArgumentException>(() => new IndexWriter(directory, config)).ParamName);
        }
    }

    [Theory(DisplayName = "Repeated Text Fields: Steps too large to add up do not stop the writer")]
    [InlineData(1_100_000_000)]
    [InlineData(int.MaxValue)]
    public void HugePositionSteps_DoNotStopTheWriter(int step)
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = new SteppingAnalyser(step), StoreTermVectors = true }))
        {
            writer.AddDocument(Document(0, "red"));
            writer.AddDocument(Document(1, "red", "apple", "pie", "red"));
            writer.AddDocument(Document(2, "pie"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal([0, 1], Search(searcher, new TermQuery("body", "red")));
        Assert.Equal([1, 2], Search(searcher, new TermQuery("body", "pie")));
        // The end of a word is one past its position, so that has to fit as well.
        Assert.Equal([1], Search(searcher, new SpanNearQuery([new SpanTermQuery("body", "red"), new SpanTermQuery("body", "pie")], int.MaxValue, inOrder: false)));
        int[] positions = Assert.Single(searcher.GetSegmentReaders()[0].GetTermVectors(1)!["body"], static entry => entry.Term == "red").Positions!;
        Assert.Equal(Math.Min(step - 1, int.MaxValue - 1), positions[0]);
        Assert.Equal(int.MaxValue - 1, positions[1]);
    }

    [Fact(DisplayName = "Repeated Text Fields: The gap also keeps values apart past a billion positions")]
    public void Gap_AppliesAtHighPositions()
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = new SteppingAnalyser(1_100_000_000, "red") }))
        {
            writer.AddDocument(Document(0, "red", "apple"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Empty(Search(searcher, new PhraseQuery("body", "red", "apple")));
        Assert.Empty(Search(searcher, new PhraseQuery("body", Gap - 1, "red", "apple")));
        Assert.Equal([0], Search(searcher, new PhraseQuery("body", Gap, "red", "apple")));
    }

    /// <summary>One word for each value, a large step after the one before it. If a word is given, only that one takes the step.</summary>
    private sealed class SteppingAnalyser(int step, string? only = null) : IAnalyser, IThreadLocalAnalyser
    {
        public IAnalyser CreateThreadLocalAnalyser() => this;

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
            => sink.Add(input, 0, input.Length, Token.DefaultType, only is null || input.SequenceEqual(only) ? step : 1);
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
