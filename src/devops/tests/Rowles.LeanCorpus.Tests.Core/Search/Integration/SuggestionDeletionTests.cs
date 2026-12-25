using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Suggestions;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Suggestions count live documents only, and equal counts always come back in the same order.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class SuggestionDeletionTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public SuggestionDeletionTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Theory(DisplayName = "Suggestions: Deleted documents are not counted")]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletedDocuments_AreNotCounted(bool soft)
    {
        using var directory = NewIndex($"deleted-{soft}", ["planet", "planet", "planet", "planes", "planes", "plants"], writer =>
        {
            foreach (string id in new[] { "0", "1", "5" })
            {
                if (soft)
                    writer.SoftDeleteDocuments(new TermQuery("id", id));
                else
                    writer.DeleteDocuments(new TermQuery("id", id));
            }
        });
        using var searcher = new IndexSearcher(directory);

        Assert.Equal([("planes", 2), ("planet", 1)], searcher.Suggest("plan", "body", 10));
        Assert.Equal([("planes", 2), ("planet", 1)],
            DidYouMeanSuggester.Suggest(searcher, "body", "planer").Select(static found => (found.Term, found.DocFrequency)));
        Assert.Equal(2, SpellIndex.Build(searcher, "body").TermCount);
    }

    [Fact(DisplayName = "Suggestions: Equal counts are ordered by term, whatever order they were indexed in")]
    public void EqualCounts_AreOrderedByTerm()
    {
        string[] words = [.. Enumerable.Range(0, 40).Select(static i => $"word{(char)('a' + i % 26)}{(char)('a' + i / 26)}")];
        string[] expected = [.. words.Order(StringComparer.Ordinal).Take(10)];
        for (int seed = 0; seed < 5; seed++)
        {
            string[] shuffled = [.. words];
            new Random(seed).Shuffle(shuffled); // NOSONAR: a fixed seed keeps the test repeatable.
            using var directory = NewIndex($"ties-{seed}", shuffled, static _ => { });
            using var searcher = new IndexSearcher(directory);

            Assert.Equal(expected, searcher.Suggest("word", "body", 10).Select(static found => found.Term));
            Assert.Equal(expected, DidYouMeanSuggester.Suggest(searcher, "body", "word", maxEdits: 2, topN: 10).Select(static found => found.Term));
        }
    }

    private MMapDirectory NewIndex(string name, string[] words, Action<IndexWriter> change)
    {
        string path = Path.Combine(_fixture.Path, $"suggestion-{name}");
        Directory.CreateDirectory(path);
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig
        {
            DurableCommits = false, SoftDeletesEnabled = true, MergePolicy = NoMergePolicy.Instance, MaxBufferedDocs = 7,
        }))
        {
            for (int id = 0; id < words.Length; id++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                document.Add(new TextField("body", words[id]));
                writer.AddDocument(document);
            }
            writer.Commit();
            change(writer);
            writer.Commit();
        }
        return new MMapDirectory(path);
    }
}
