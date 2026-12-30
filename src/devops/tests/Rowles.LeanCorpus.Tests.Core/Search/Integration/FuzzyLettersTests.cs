using System.Text;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Suggestions;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Fuzzy search counts letters, in every script, and agrees with highlighting and spelling suggestions.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class FuzzyLettersTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    // Letters of one to four UTF-8 bytes. The last ones take two characters in a .NET string.
    private static readonly string[] Letters = ["a", "e", "t", "é", "è", "λ", "ο", "中", "国", "𠀀", "😀"];

    [Theory(DisplayName = "Fuzzy: One wrong letter is one edit in every language")]
    [InlineData("cafe", "café")]
    [InlineData("café", "cafe")]
    [InlineData("grosse", "grösse")]
    [InlineData("θαλασσα", "θάλασσα")]
    [InlineData("图书官", "图书馆")]
    [InlineData("书馆", "图书馆")]
    [InlineData("ab😀", "abc")]
    [InlineData("abcd", "abc𠀀")]
    public void OneWrongLetter_IsOneEdit(string search, string word)
    {
        using MMapDirectory directory = Index([[word, "something"], ["else"]]);
        using var searcher = new IndexSearcher(directory);

        Assert.Equal([0], Find(searcher, new FuzzyQuery("word", search, 1)));
        Assert.Empty(Find(searcher, new FuzzyQuery("word", search, 0)));
        Assert.Equal([word], DidYouMeanSuggester.Suggest(searcher, "word", search, 1, 10).Select(static found => found.Term));
        Assert.True(new TermPattern(new FuzzyQuery("word", search, 1)).Matches(word));
    }

    [Theory(DisplayName = "Fuzzy: Search, highlighting and suggestions find the words of a plain calculation")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void EveryRoute_FindsTheWordsOfAPlainCalculation(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string[][] segments = [.. Enumerable.Range(0, 3).Select(_ => Enumerable.Range(0, 250).Select(_ => Word(random, 7)).Distinct().ToArray())];
        string[] documents = [.. segments.SelectMany(static words => words)];
        using MMapDirectory directory = Index(segments);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(3, searcher.GetSegmentReaders().Count);
        var spelling = SpellIndex.Build(searcher, "word");
        int matches = 0;

        for (int round = 0; round < 60; round++)
        {
            string search = round % 2 == 0 ? Word(random, 7) : documents[random.Next(documents.Length)];
            for (int edits = 0; edits <= 2; edits++)
            {
                string where = $"'{search}' with {edits} edits: ";
                var query = new FuzzyQuery("word", search, edits, maxExpansions: 1_000);
                var near = documents.Distinct().Select(word => (Word: word, Distance: Distance(search, word))).Where(match => match.Distance <= edits).ToDictionary(static match => match.Word, static match => match.Distance);
                int[] expected = [.. Enumerable.Range(0, documents.Length).Where(i => near.ContainsKey(documents[i]))];
                Assert.Equal(where + string.Join(' ', expected), where + string.Join(' ', Find(searcher, query)));
                matches += expected.Length;

                var pattern = new TermPattern(query);
                foreach (string word in documents)
                    Assert.True(pattern.Matches(word) == near.ContainsKey(word), $"{where}'{word}' in the highlighter");

                if (edits == 0)
                    continue;
                var suggested = spelling.Suggest(search, edits, 1_000).Select(static found => (found.Term, found.EditDistance)).OrderBy(static found => found.Term, StringComparer.Ordinal);
                Assert.Equal(near.Where(match => match.Key != search).Select(static match => (match.Key, match.Value)).OrderBy(static match => match.Key, StringComparer.Ordinal), suggested);
            }
        }

        Assert.True(matches > 1_000, $"Only {matches} matches.");
    }

    [Theory(DisplayName = "Fuzzy: With more matches than the limit, the closest words are kept")]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(20)]
    [InlineData(200)]
    public void WithMoreMatchesThanTheLimit_TheClosestWordsAreKept(int limit)
    {
        var random = new Random(77); // NOSONAR: S2245, repeatable test data.
        string[][] segments = [.. Enumerable.Range(0, 3).Select(_ => Enumerable.Range(0, 400).Select(_ => Word(random, 4)).Distinct().ToArray())];
        string[] documents = [.. segments.SelectMany(static words => words)];
        using MMapDirectory directory = Index(segments);
        using var searcher = new IndexSearcher(directory);
        int cut = 0;

        foreach (string search in new[] { "ate", "中国", "éλ", "a", "a😀", "tttttt" })
        {
            string[] near = [.. documents.Distinct().Select(word => (Word: word, Distance: Distance(search, word))).Where(static match => match.Distance <= 2)
                .OrderBy(static match => match.Distance).ThenBy(static match => Encoding.UTF8.GetBytes(match.Word), Comparer<byte[]>.Create(static (a, b) => a.AsSpan().SequenceCompareTo(b)))
                .Select(static match => match.Word)];
            HashSet<string> kept = [.. near.Take(limit)];
            cut += near.Length > limit ? 1 : 0;
            int[] expected = [.. Enumerable.Range(0, documents.Length).Where(i => kept.Contains(documents[i]))];
            Assert.Equal((search, string.Join(' ', expected)), (search, string.Join(' ', Find(searcher, new FuzzyQuery("word", search, 2, limit)))));
        }

        Assert.True(cut > 0 || limit == 200, "No search had more matches than the limit.");
    }

    [Theory(DisplayName = "Fuzzy: Without a number, the length of the word decides the edits")]
    [InlineData("", 0)]
    [InlineData("to", 0)]
    [InlineData("é😀", 0)]
    [InlineData("中国", 0)]
    [InlineData("tea", 1)]
    [InlineData("图书馆", 1)]
    [InlineData("tests", 1)]
    [InlineData("a😀b😀c", 1)]
    [InlineData("search", 2)]
    [InlineData("θάλασσα", 2)]
    [InlineData("searching", 2)]
    public void WithoutANumber_TheLengthDecides(string word, int expected)
    {
        Assert.Equal(expected, FuzzyQuery.DefaultMaxEdits(word));
        var query = new FuzzyQuery("word", word);
        Assert.Equal((expected, FuzzyQuery.DefaultMaxExpansions), (query.MaxEdits, query.MaxExpansions));
        Assert.Equal(query, new FuzzyQuery("word", word, expected));
        Assert.Equal(query, QueryBuilder.Fuzzy("word", word));
        // A number is a number, on a short word too.
        Assert.Equal(2, new FuzzyQuery("word", word, 2).MaxEdits);
        Assert.Equal(2, QueryBuilder.Fuzzy("word", word, 2).MaxEdits);
    }

    private static int[] Find(IndexSearcher searcher, Query query)
        => [.. searcher.Search(query, 10_000, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId).Order()];

    private MMapDirectory Index(string[][] segments)
    {
        var directory = new MMapDirectory(Path.Combine(fixture.Path, $"letters-{Guid.NewGuid():N}"));
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        foreach (string[] words in segments)
        {
            foreach (string word in words)
            {
                var document = new LeanDocument();
                document.Add(new StringField("word", word));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        return directory;
    }

    private static string Word(Random random, int longest)
        => string.Concat(Enumerable.Range(0, random.Next(1, longest + 1)).Select(_ => Letters[random.Next(Letters.Length)]));

    private static int Distance(string left, string right)
    {
        Rune[] a = [.. left.EnumerateRunes()];
        Rune[] b = [.. right.EnumerateRunes()];
        var table = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++)
        {
            for (int j = 0; j <= b.Length; j++)
            {
                table[i, j] = i == 0 || j == 0
                    ? i + j
                    : Math.Min(Math.Min(table[i - 1, j], table[i, j - 1]) + 1, table[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }
        }

        return table[a.Length, b.Length];
    }
}
