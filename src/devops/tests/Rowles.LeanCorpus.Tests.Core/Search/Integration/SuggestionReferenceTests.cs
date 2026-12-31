using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Suggestions;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Tests.Core.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search.Suggestions;

/// <summary>Suggestions compared with what a plain look at every term and document gives.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SuggestionReferenceTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory(DisplayName = "Spelling: every term within the edits is found, best first")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Spelling_FindsEveryTermWithinTheEdits(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        for (int round = 0; round < 40; round++)
        {
            int letters = random.Next(2, 6), longest = random.Next(1, 14);
            string Word() => new([.. Enumerable.Range(0, random.Next(1, longest + 1)).Select(_ => (char)('a' + random.Next(letters)))]);
            var terms = Enumerable.Range(0, random.Next(1, 400)).Select(_ => Word()).Distinct().Select(term => (Term: term, DocFreq: random.Next(1, 6))).ToList();
            var index = SpellIndex.BuildFromTerms(terms);
            string Swap(string word, int swaps)
            {
                char[] swapped = word.ToCharArray();
                for (int i = 0; i < swaps && swapped.Length > 1; i++)
                {
                    int at = random.Next(1, swapped.Length);
                    (swapped[at - 1], swapped[at]) = (swapped[at], swapped[at - 1]);
                }

                return new string(swapped);
            }

            for (int i = 0; i < 30; i++)
            {
                string query = random.Next(3) == 0 ? Swap(terms[random.Next(terms.Count)].Term, random.Next(1, 3)) : Word();
                int edits = random.Next(0, 5), count = random.Next(4) == 0 ? int.MaxValue : random.Next(1, 8);
                var expected = terms.Where(term => term.Term != query)
                    .Select(term => (term.Term, Distance: EditDistanceTable.Distance(query, term.Term), term.DocFreq))
                    .Where(term => term.Distance <= edits)
                    .OrderByDescending(static term => term.DocFreq / (1f + term.Distance)).ThenBy(static term => term.Distance)
                    .ThenBy(static term => term.Term, StringComparer.Ordinal).Take(count);
                Assert.Equal(expected, index.Suggest(query, edits, count).Select(static found => (found.Term, found.EditDistance, found.DocFrequency)));
            }
        }
    }

    [Theory(DisplayName = "Spelling: two swapped letters are one edit, at the start, in the middle and at the end")]
    [InlineData("hte", "the")]
    [InlineData("libarry", "library")]
    [InlineData("Oxfodr", "Oxford")]
    [InlineData("图馆书", "图书馆")]
    public void Spelling_SwappedLettersAreOneEdit(string query, string word)
    {
        var index = SpellIndex.BuildFromTerms([(word, 3), ("Aberystwyth", 1)]);
        Assert.Equal([(word, 1)], index.Suggest(query, 1).Select(static found => (found.Term, found.EditDistance)));
        Assert.Equal([(word, 1)], index.Suggest(query, 2).Select(static found => (found.Term, found.EditDistance)));
    }

    [Fact(DisplayName = "Spelling: long words, and edits without end, are compared as well")]
    public void Spelling_OfLongWords()
    {
        string word = new('a', 400);
        var index = SpellIndex.BuildFromTerms([(word, 1), (word + "b", 2), (word[..^5], 1), ("cat", 1)]);
        Assert.Equal([word + "b"], index.Suggest(word, 2).Select(static found => found.Term));
        Assert.Equal(["cat"], index.Suggest("cot", 1, int.MaxValue).Select(static found => found.Term));
        Assert.Equal(4, index.Suggest("cot", int.MaxValue, int.MaxValue).Count);
    }

    [Fact(DisplayName = "Spelling: searches that ask together share one index, and unknown fields are not kept")]
    public void Spelling_BuildsOneIndex()
    {
        using var directory = Create("one_index", [["Leeds"], ["Leads"]]);
        using var searcher = new IndexSearcher(directory);
        Parallel.For(0, 8, _ => Assert.NotEmpty(DidYouMeanSuggester.Suggest(searcher, "body", "Leeds")));

        for (int i = 0; i < 50; i++)
            Assert.Empty(DidYouMeanSuggester.Suggest(searcher, $"no field {i}", "Leeds"));

        Assert.Equal(1, DidYouMeanSuggester.CachedFieldCount(searcher));
    }

    [Theory(DisplayName = "Completion: the next word is found however rare it is")]
    [InlineData(1)]
    [InlineData(50)]
    public void Completion_FindsRareNextWords(int count)
    {
        // Each of the first hundred words is in many documents, and none of them after "Thames".
        var texts = Enumerable.Range(0, 300).Select(static i => (string[])[$"common{i % 100:D3}", "river"]).Append(["the", "Thames", "corniche"]);
        using var directory = Create($"rare_{count}", texts);
        using var searcher = new IndexSearcher(directory);

        Assert.Equal([("corniche", 1)], searcher.SuggestNext("Thames co", "body", count, new Words()));
        Assert.Equal([("corniche", 1)], searcher.SuggestNext("Thames ", "body", count, new Words()));
    }

    [Theory(DisplayName = "Completion: the next word agrees with a look at every document")]
    [InlineData(1)]
    [InlineData(2)]
    public void Completion_AgreesWithEveryDocument(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string[] vocabulary = [.. Enumerable.Range(0, 30).Select(static i => $"{(char)('a' + (i % 3))}{(char)('a' + (i / 3))}")];
        // Common words come first, so that some are rare. "+" puts the next word at the same position and "_" leaves one out.
        string Draw() => vocabulary[(int)(vocabulary.Length * Math.Pow(random.NextDouble(), 3))];
        string[] Text(int length) => [.. Enumerable.Range(0, length).SelectMany(_ => random.Next(6) switch { 0 => (string[])["_", Draw()], 1 => [Draw(), "+", Draw()], _ => [Draw()] })];
        string[][] texts = [.. Enumerable.Range(0, 200).Select(_ => Text(random.Next(1, 12)))];
        using var directory = Create($"every_{seed}", texts, deleteEvery: 7);
        using var searcher = new IndexSearcher(directory);
        var documents = texts.Where(static (_, i) => i % 7 != 0).Select(Positions).ToArray();

        for (int round = 0; round < 300; round++)
        {
            string[] input = Text(random.Next(1, 4));
            bool startsNewTerm = random.Next(2) == 0;
            var words = Positions(input);
            int last = words.Keys.Max();
            string[] prefixes = startsNewTerm ? [""] : [.. words[last]];
            if (!startsNewTerm)
                words.Remove(last);
            int next = startsNewTerm ? last + 1 : last;
            int count = random.Next(1, 6);

            var expected = vocabulary.Where(term => prefixes.Any(prefix => term.StartsWith(prefix, StringComparison.Ordinal)))
                .Select(term => (Term: term, DocFreq: documents.Count(document => document.Keys.Any(position =>
                    document[position].Contains(term) && words.All(word => document.TryGetValue(position - next + word.Key, out var there) && there.Overlaps(word.Value))))))
                .Where(static term => term.DocFreq > 0).OrderByDescending(static term => term.DocFreq).ThenBy(static term => term.Term, StringComparer.Ordinal).Take(count);
            string text = string.Join(' ', input) + (startsNewTerm ? " " : "");
            Assert.Equal(expected, searcher.SuggestNext(text, "body", count, new Words()));
        }
    }

    [Fact(DisplayName = "Completion: a context counts the documents that the context query finds")]
    public void Completion_WithAContext()
    {
        using var directory = Create("context", Enumerable.Range(0, 60).Select(static i => (string[])[i % 2 == 0 ? "even" : "odd", $"word{i % 5}", i % 3 == 0 ? "three" : "other"]));
        using var searcher = new IndexSearcher(directory);
        Query[] contexts =
        [
            new TermQuery("body", "even"), new PrefixQuery("body", "o"), new MatchAllDocsQuery(), new TermQuery("body", "absent"),
            new BooleanQuery.Builder().Add(new TermQuery("body", "even"), Occur.Must).Add(new TermQuery("body", "three"), Occur.MustNot).Build(),
            new RrfQuery().Add(new TermQuery("body", "even")).Add(new TermQuery("body", "three")),
            new MoreLikeThisQuery(4, ["body"], new MoreLikeThisParameters { MinWordLength = 1 }),
        ];
        foreach (var context in contexts)
        {
            var found = searcher.Search(context, int.MaxValue).ScoreDocs.Select(static hit => hit.DocId).ToHashSet();
            var expected = Enumerable.Range(0, 5).Select(i => (Term: $"word{i}", DocFreq: found.Count(document => document % 5 == i)))
                .Where(static term => term.DocFreq > 0).OrderByDescending(static term => term.DocFreq).ThenBy(static term => term.Term, StringComparer.Ordinal);
            Assert.Equal(expected, searcher.Suggest("wor", "body", 10, new Words(), context));
            Assert.Equal(expected.Take(2), searcher.Suggest("wor", "body", 2, new Words(), context));
            Assert.Empty(searcher.Suggest("wor", "body", 0, new Words(), context));
        }
    }

    private static Dictionary<int, HashSet<string>> Positions(string[] text)
    {
        var positions = new Dictionary<int, HashSet<string>>();
        int position = -1, step = 1;
        foreach (string word in text)
        {
            if (word == "+")
                step = 0;
            else if (word == "_")
                step = position < 0 ? 1 : 2;
            else
            {
                position += step;
                step = 1;
                if (!positions.TryGetValue(position, out var words))
                    positions[position] = words = [];
                words.Add(word);
            }
        }

        return positions;
    }

    private MMapDirectory Create(string name, IEnumerable<string[]> texts, int deleteEvery = 0)
    {
        string path = System.IO.Path.Combine(fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = new Words(), StoreTermVectors = true, MergeThreshold = 1_000 });
        int number = 0;
        foreach (string[] text in texts)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", string.Join(' ', text)));
            document.Add(new StringField("deleted", deleteEvery > 0 && number % deleteEvery == 0 ? "yes" : "no"));
            writer.AddDocument(document);
            if (++number % 50 == 0)
                writer.Commit();
        }

        writer.Commit();
        writer.DeleteDocuments(new TermQuery("deleted", "yes"));
        writer.Commit();
        return directory;
    }

    /// <summary>Words between spaces. "+" puts the next word at the same position, and "_" leaves a position out.</summary>
    private sealed class Words : IThreadLocalAnalyser
    {
        public IAnalyser CreateThreadLocalAnalyser() => this;

        public List<Token> Analyse(ReadOnlySpan<char> input)
        {
            var sink = new MaterialisingTokenSink();
            Analyse(input, sink);
            return sink.Tokens;
        }

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            int step = 1;
            bool isFirst = true;
            foreach (var range in input.Split(' '))
            {
                var word = input[range];
                if (word is "+")
                    step = 0;
                else if (word is "_")
                    step = isFirst ? 1 : 2;
                else if (!word.IsEmpty)
                {
                    sink.Add(word, range.Start.Value, range.End.Value, Token.DefaultType, step);
                    step = 1;
                    isFirst = false;
                }
            }
        }
    }
}
