using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Marked words compared with the words that make the document match: a word searched on its own is marked everywhere,
/// and a word of a phrase only where the whole phrase stands.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class HighlightReferenceTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly string[] s_words = ["red", "apple", "pie", "one", "two"];

    [Theory(DisplayName = "Highlight: Term vectors mark the words that make a document match")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void TermVectors_MarkTheMatchingWords(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string[][] texts = [.. Enumerable.Range(0, 40).Select(_ => Words(random, random.Next(1, 12)))];
        using MMapDirectory directory = Index(texts);
        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        var highlighter = new TermVectorHighlighter("[", "]");
        int marked = 0;
        for (int round = 0; round < 60; round++)
        {
            // Up to three phrases of different lengths, and sometimes a word on its own.
            var phrases = Enumerable.Range(0, random.Next(1, 4)).Select(_ => (Terms: Words(random, random.Next(2, 5)), Slop: Math.Max(0, random.Next(-3, 4)))).ToArray();
            string? alone = random.Next(3) == 0 ? s_words[random.Next(s_words.Length)] : null;
            var builder = new BooleanQuery.Builder();
            foreach (var (terms, slop) in phrases)
                builder.Add(new PhraseQuery("text", slop, terms), Occur.Should);
            if (alone is not null)
                builder.Add(new TermQuery("text", alone), Occur.Should);
            BooleanQuery query = builder.Build();
            HashSet<int> found = [.. searcher.Search(query, 100, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId)];

            for (int document = 0; document < texts.Length; document++)
            {
                string[] words = texts[document];
                var expected = new SortedSet<int>(Enumerable.Range(0, words.Length).Where(i => words[i] == alone));
                foreach (var (terms, slop) in phrases)
                    AddPhrases(words, terms, slop, [], expected);
                string expectedText = string.Join(' ', words.Select((word, i) => expected.Contains(i) ? $"[{word}]" : word));

                List<TermVectorEntry> vectors = reader.GetTermVectors(document)!["text"];
                string where = $"{string.Join(" or ", phrases.Select(static phrase => $"\"{string.Join(' ', phrase.Terms)}\"~{phrase.Slop}"))} or {alone}: ";
                Assert.Equal(where + expectedText, where + highlighter.GetBestFragment(string.Join(' ', words), query, vectors));
                Assert.True((expected.Count > 0) == found.Contains(document), $"{where}{expectedText} is{(found.Contains(document) ? "" : " not")} found.");
                marked += expected.Count;
            }
        }
        Assert.True(marked > 500, $"Only {marked} words were marked.");
    }

    [Theory(DisplayName = "Highlight: The words of a phrase with choices are marked where the search finds them")]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void PhraseWithChoices_MarksTheMatchingWords(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string[][] texts = [.. Enumerable.Range(0, 40).Select(_ => Words(random, random.Next(1, 9)))];
        using MMapDirectory directory = Index(texts);
        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        var highlighter = new TermVectorHighlighter("[", "]");
        int marked = 0;
        for (int round = 0; round < 120; round++)
        {
            string[][] groups = [.. Enumerable.Range(0, random.Next(2, 5)).Select(_ => Words(random, random.Next(1, 3)).Distinct().ToArray())];
            var places = new int[groups.Length];
            for (int i = 1; i < places.Length; i++)
                places[i] = places[i - 1] + (random.Next(4) == 0 ? 2 : 1);
            int slop = Math.Max(0, random.Next(-2, 4));
            var query = new MultiPhraseQuery("text", groups, places, slop);
            HashSet<int> found = [.. searcher.Search(query, 100, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId)];
            for (int document = 0; document < texts.Length; document++)
            {
                string[] words = texts[document];
                var expected = new SortedSet<int>();
                AddChoices([], 0);
                string expectedText = string.Join(' ', words.Select((word, i) => expected.Contains(i) ? $"[{word}]" : word));
                string where = $"\"{string.Join(' ', groups.Select(static group => string.Join('/', group)))}\"~{slop} at {string.Join(',', places)}: ";
                Assert.Equal(where + expectedText, where + highlighter.GetBestFragment(string.Join(' ', words), query, reader.GetTermVectors(document)!["text"]));
                Assert.True((expected.Count > 0) == found.Contains(document), $"{where}{expectedText} is{(found.Contains(document) ? "" : " not")} found.");
                marked += expected.Count;

                // Every choice of a word for each place, in order, with the distances that differ least from the phrase.
                void AddChoices(int[] chosen, int moved)
                {
                    if (moved > slop)
                        return;
                    if (chosen.Length == groups.Length)
                    {
                        expected.UnionWith(chosen);
                        return;
                    }
                    int place = chosen.Length;
                    for (int i = place == 0 ? 0 : chosen[^1]; i < words.Length; i++)
                    {
                        if (groups[place].Contains(words[i]))
                            AddChoices([.. chosen, i], place == 0 ? 0 : moved + Math.Abs(i - chosen[^1] - (places[place] - places[place - 1])));
                    }
                }
            }
        }
        Assert.True(marked > 500, $"Only {marked} words were marked.");
    }

    [Fact(DisplayName = "Highlight: Two terms at one position are not two words of a phrase")]
    public void TermsAtOnePosition_AreOneWord()
    {
        // An analyser that adds a synonym puts both terms in the same place, where the search counts one word.
        List<TermVectorEntry> together = [new("apple", 1, [0], null, [0], [5]), new("fruit", 1, [0], null, [0], [5])];
        List<TermVectorEntry> apart = [new("apple", 1, [0], null, [0], [5]), new("fruit", 1, [1], null, [6], [11])];
        var highlighter = new TermVectorHighlighter("[", "]");
        var phrase = new PhraseQuery("text", 2, "apple", "fruit");
        Assert.Equal("apple fruit", highlighter.GetBestFragment("apple fruit", phrase, together));
        Assert.Equal("[apple] [fruit]", highlighter.GetBestFragment("apple fruit", phrase, apart));
    }

    [Theory(DisplayName = "Highlight: Words of another value of the field are not marked")]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void SeveralValues_AreMarkedOneByOne(int seed, bool stemmed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string[] towns = ["leeds", "york", "towns", "walking", "hills", "bath", "rivers", "ely"];
        string[] stems = stemmed ? ["leed", "york", "town", "walk", "hill", "bath", "river", "eli"] : towns;
        IAnalyser analyser = stemmed ? StemmerAnalyser.Porter() : new StandardAnalyser();
        string[][] documents = [.. Enumerable.Range(0, 40).Select(_ => Enumerable.Range(0, random.Next(1, 6)).Select(_ => new string(' ', Math.Max(0, random.Next(-4, 7)))
            + string.Join(' ', Enumerable.Range(0, random.Next(1, 7)).Select(_ => towns[random.Next(towns.Length)]))).ToArray())];
        string path = Path.Combine(fixture.Path, $"values-{seed}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { StoreTermVectors = true, DefaultAnalyser = analyser }))
        {
            foreach (string[] values in documents)
            {
                var document = new LeanDocument();
                foreach (string value in values)
                    document.Add(new TextField("text", value, true, 1f, indexOptions: FieldIndexOptions.DocsAndFreqsAndPositionsAndOffsets));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        IHighlighter[] highlighters = [new TermVectorHighlighter("[", "]"), new PostingsHighlighter("[", "]")];
        int marked = 0;
        for (int document = 0; document < documents.Length; document++)
        {
            List<TermVectorEntry> vectors = reader.GetTermVectors(document)!["text"];
            foreach (string value in documents[document])
            {
                foreach (int town in Enumerable.Range(0, towns.Length))
                {
                    string expected = value.Replace(towns[town], $"[{towns[town]}]", StringComparison.Ordinal);
                    foreach (var highlighter in highlighters)
                    {
                        string found = highlighter.GetBestFragment(value, new TermQuery("text", stems[town]), vectors);
                        Assert.True(expected == found, $"'{expected}' was marked as '{found}'. The values are '{string.Join("', '", documents[document])}'.");
                    }

                    marked += expected == value ? 0 : 1;
                }
            }
        }
        Assert.True(marked > 200, $"Only {marked} were marked.");
    }

    [Fact(DisplayName = "Highlight: Every query the plain highlighter understands is marked with term vectors")]
    public void EveryQueryThePlainHighlighterUnderstands_IsMarked()
    {
        using MMapDirectory directory = Index([["red", "apple", "pie"]]);
        using var searcher = new IndexSearcher(directory);
        List<TermVectorEntry> vectors = Assert.Single(searcher.GetSegmentReaders()).GetTermVectors(0)!["text"];
        var term = new TermQuery("text", "apple");
        var best = new DisjunctionMaxQuery();
        best.Add(term);
        Query[] queries =
        [
            term, new BooleanQuery.Builder().Add(term, Occur.Must).Add(new TermQuery("text", "red"), Occur.MustNot).Build(),
            new PhraseQuery("text", "apple"), new MultiPhraseQuery("text", [["apple", "pear"]]), new PrefixQuery("text", "apple"),
            new WildcardQuery("text", "apple"), new FuzzyQuery("text", "apple"), new TermInSetQuery("text", "apple", "pear"),
            new SynonymQuery("text", "apple", "pear"), new CombinedFieldsQuery(["text"], ["apple"]), new ConstantScoreQuery(term), best,
            new FunctionScoreQuery(term, "boost"),
        ];
        foreach (Query query in queries)
        {
            string name = query.GetType().Name;
            Assert.Equal((name, "red [apple] pie"), (name, new Highlighter("[", "]").GetBestFragment("red apple pie", query)));
            Assert.Equal((name, "red [apple] pie"), (name, new TermVectorHighlighter("[", "]").GetBestFragment("red apple pie", query, vectors)));
        }
    }

    [Theory(DisplayName = "Highlight: A snippet is a piece of the text with only whole words marked")]
    [InlineData(1)]
    [InlineData(2)]
    public void Snippet_IsAPieceOfTheText(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string[][] texts = [.. Enumerable.Range(0, 20).Select(_ => Words(random, random.Next(20, 80)).Select(word => random.Next(4) == 0 ? word : $"other{random.Next(9)}").ToArray())];
        using MMapDirectory directory = Index(texts);
        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        foreach (IHighlighter highlighter in new IHighlighter[] { new Highlighter("[", "]"), new TermVectorHighlighter("[", "]"), new HybridHighlighter("[", "]") })
        {
            for (int document = 0; document < texts.Length; document++)
            {
                string text = string.Join(' ', texts[document]);
                foreach (int length in new[] { 10, 40, 100, 1_000 })
                {
                    string word = s_words[random.Next(s_words.Length)];
                    string snippet = highlighter.GetBestFragment(text, new TermQuery("text", word), reader.GetTermVectors(document)!["text"], length);
                    string where = $"{highlighter.GetType().Name}, '{word}', {length}: {snippet}";
                    string plain = Regex.Replace(snippet, @"^\.\.\.|\.\.\.$|[\[\]]", "", RegexOptions.None, TimeSpan.FromSeconds(5));
                    Assert.True(text.Contains(plain, StringComparison.Ordinal) && plain.Length <= length, where);
                    Assert.Equal(!text.StartsWith(plain, StringComparison.Ordinal), snippet.StartsWith("...", StringComparison.Ordinal));
                    Assert.True(snippet.Contains($"[{word}]", StringComparison.Ordinal) == texts[document].Contains(word), where);
                    Assert.Empty(Regex.Matches(snippet, @"\[([^\]]*)\]", RegexOptions.None, TimeSpan.FromSeconds(5)).Where(match => match.Groups[1].Value != word));
                }
            }
        }
    }

    /// <summary>Tries every choice of a word for each place, and adds the choices that lie close enough.</summary>
    private static void AddPhrases(string[] words, string[] terms, int slop, int[] chosen, SortedSet<int> matching)
    {
        if (chosen.Length == terms.Length)
        {
            var starts = chosen.Select(static (position, place) => position - place).ToArray();
            if (starts.Max() - starts.Min() <= slop)
                matching.UnionWith(chosen);
            return;
        }
        for (int i = 0; i < words.Length; i++)
        {
            if (words[i] == terms[chosen.Length] && !chosen.Contains(i))
                AddPhrases(words, terms, slop, [.. chosen, i], matching);
        }
    }

    private static string[] Words(Random random, int count)
        => [.. Enumerable.Range(0, count).Select(_ => s_words[random.Next(s_words.Length)])];

    private MMapDirectory Index(string[][] texts)
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { StoreTermVectors = true });
        foreach (string[] words in texts)
        {
            var document = new LeanDocument();
            document.Add(new TextField("text", string.Join(' ', words), stored: false, boost: 1,
                indexOptions: FieldIndexOptions.DocsAndFreqsAndPositionsAndOffsets));
            writer.AddDocument(document);
        }
        writer.Commit();
        return directory;
    }
}
