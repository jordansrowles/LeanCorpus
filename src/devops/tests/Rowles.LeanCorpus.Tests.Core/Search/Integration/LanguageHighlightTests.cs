using Rowles.LeanCorpus.Tests.Analysis;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>Highlighting without term vectors, on fields whose analyser changes the words.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class LanguageHighlightTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "language_highlight_");

    public LanguageHighlightTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>The language, the search, and the text with the words that must be marked.</summary>
    public static TheoryData<string, string, string> MarkedTexts => new()
    {
        { "en", "universities", "Two [universities] in Leeds, one [university] in York" },
        { "en", "running", "She was [running] late for the [run]" },
        { "en", "Universit*", "The [University] of Bath" },
        { "en", "runing~1", "She was [running] late for the [run]" },
        { "de", "Haus", "Alte [Häuser] in Bath" },
        { "de", "häus*", "Alte [Häuser] in Bath" },
        { "fr", "cheval", "Les [chevaux] du Yorkshire" },
        { "fr", "but", "Le [but] du match" },
        { "es", "corazón", "Dos [corazones] y un coral" },
        { "it", "università", "Le [università] di Roma" },
        { "pt", "cidade", "As [cidades] do norte" },
        { "nl", "boek", "Twee [boeken] in York" },
        { "ru", "книга", "Мои [книги] здесь" },
        { "ar", "الكتاب", "هذا [كتاب] جديد" },
        { "el", "λογοι", "Ο [λόγος] του Γιώργου" },
        { "el", "ΛΌΓ*", "Ο [λόγος] του Γιώργου" },
        { "cs", "mesto", "Staré [město] a nová [města]" },
        { "pl", "KSIĄŻKA", "Dwie [książki] z Łodzi" },
        { "hu", "könyv", "A [könyvek] Budapesten" },
        { "ro", "oraş", "În [orașul] vechi" },
        { "sv", "flicka", "De små [flickorna] i Göteborg" },
        { "da", "dreng", "Alle [drengene] i Århus" },
        { "no", "gutt", "Alle [guttene] i Ålesund" },
        { "fi", "talo", "Vanhat [talot] ja [talossa]" },
        { "sk", "mačka", "Dve [mačky] v Yorku" },
        { "zh", "中国", "我爱[中国]" },
        { "ja", "東京", "[東京]に行く" },
        { "ko", "서울", "[서울] 부산" },
        { "th", "กรุงเทพ", "[กรุงเทพ] เชียงใหม่" },
        { "lo", "ວຽງຈັນ", "[ວຽງຈັນ] ປາກເຊ" },
        { "my", "ရန်ကုန်", "[ရန်ကုန်] မန္တလေး" },
        { "km", "ភ្នំពេញ", "[ភ្នំពេញ] សៀមរាប" },
    };

    [Theory(DisplayName = "Highlight: the words that match are marked in every language")]
    [MemberData(nameof(MarkedTexts))]
    public void WithAnalyser_MarksTheMatchingWords(string language, string search, string marked)
    {
        IAnalyser analyser = LexiconFixtures.CreateAnalyser(language);
        Query query = new AnalysingQueryParser("body", analyser).Parse(search);
        string text = marked.Replace("[", "").Replace("]", "");

        Assert.Equal(marked, new Highlighter("[", "]", analyser).GetBestFragment(text, query));
        Assert.Equal(marked, new HybridHighlighter("[", "]", analyser).GetBestFragment(text, query));
        Assert.Equal(marked, new TermVectorHighlighter("[", "]", analyser).GetBestFragment(text, query));
        Assert.Equal(marked, new TermVectorHighlighter("[", "]", analyser).GetBestFragment(text, query, VectorsWithoutOffsets(analyser, text)));
        Assert.Equal(marked, new HybridHighlighter("[", "]", analyser).GetBestFragment(text, query, VectorsWithoutOffsets(analyser, text)));
    }

    [Fact(DisplayName = "Highlight: every built-in language is covered")]
    public void MarkedTexts_CoverEveryLanguage() =>
        Assert.Equal(AnalyserFactory.SupportedLanguages.Order(), MarkedTexts.Select(static row => row.Data.Item1).Distinct().Order());

    [Theory(DisplayName = "Highlight: the same words are marked with an analyser as with term vector offsets")]
    [InlineData("en", 1, "The runner was running past two universities, the University of York and a running house near the houses")]
    [InlineData("en", 2, "Houses housed runners; RUN and run! It's the teacher's teaching that taught teachers")]
    [InlineData("de", 3, "Häuser Haus Hauses Straße Strassen über Überfluss Bäcker backen Bäckerei der die das schöne Schönheit")]
    [InlineData("fr", 4, "Les chevaux du cheval mangent la pomme et les pommes près de l'école des écoliers célèbres")]
    [InlineData("ru", 5, "Книги книга книгу ёлка елки ёлки в на города город городов")]
    [InlineData("ko", 6, "대한민국 서울 대한민국大韓民國 서울 iPhone手機 부산")]
    public void WithAnalyser_MarksTheSameWordsAsOffsets(string language, int seed, string vocabulary)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        IAnalyser analyser = LexiconFixtures.CreateAnalyser(language);
        string[] words = vocabulary.Split(' ');
        string[] texts = [.. Enumerable.Range(0, 40).Select(_ => string.Join(random.Next(4) == 0 ? ", " : " ", random.GetItems(words, random.Next(1, 15))))];
        using MMapDirectory directory = Index(texts, language);
        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        string[] terms = [.. Enumerable.Range(0, texts.Length).SelectMany(document => reader.GetTermVectors(document) is { } fields && fields.TryGetValue("body", out var entries) ? entries : []).Select(static entry => entry.Term).Distinct().Order(StringComparer.Ordinal)];
        var highlighter = new Highlighter("[", "]", analyser);
        var reference = new TermVectorHighlighter("[", "]");
        int marked = 0;
        for (int round = 0; round < 100; round++)
        {
            string term = terms[random.Next(terms.Length)];
            Query query = random.Next(4) switch
            {
                0 => new PrefixQuery("body", term[..random.Next(1, term.Length + 1)]),
                1 => new WildcardQuery("body", "*" + term[random.Next(term.Length)..]),
                2 => new FuzzyQuery("body", term, 1),
                _ => new TermQuery("body", term),
            };
            for (int document = 0; document < texts.Length; document++)
            {
                if (reader.GetTermVectors(document) is not { } fields || !fields.TryGetValue("body", out var vectors))
                    continue;
                string expected = reference.GetBestFragment(texts[document], query, vectors, 1000);
                Assert.Equal($"{Describe(query)}: {expected}", $"{Describe(query)}: {highlighter.GetBestFragment(texts[document], query, null, 1000)}");
                marked += expected.Count(static letter => letter == '[');
            }
        }
        Assert.True(marked > 500, $"Only {marked} words were marked.");
    }

    [Fact(DisplayName = "Highlight: offsets show that nothing matches, so the text itself is not searched")]
    public void OffsetsWithoutMatch_MarkNothing()
    {
        // The index holds "pomm" and "cheval", so neither search finds this text.
        using MMapDirectory directory = Index(["les pommes du cheval"], "fr");
        using var searcher = new IndexSearcher(directory);
        var vectors = Assert.Single(searcher.GetSegmentReaders()).GetTermVectors(0)!["body"];
        Query[] queries = [new WildcardQuery("body", "*mes"), new TermQuery("body", "pommes")];

        foreach (Query query in queries)
        {
            Assert.Equal(0, searcher.Count(query));
            Assert.Equal("les pommes du cheval", new TermVectorHighlighter("[", "]").GetBestFragment("les pommes du cheval", query, vectors));
            Assert.Equal("les pommes du cheval", new HybridHighlighter("[", "]").GetBestFragment("les pommes du cheval", query, vectors));
        }
        Assert.Equal("les [pommes] du cheval", new TermVectorHighlighter("[", "]").GetBestFragment("les pommes du cheval", new TermQuery("body", "pomm"), vectors));
    }

    [Fact(DisplayName = "Highlight: without an analyser the text itself is compared, as before")]
    public void WithoutAnalyser_ComparesTheText()
    {
        Query query = new QueryParser("body", AnalyserFactory.Create("en")).Parse("running");

        Assert.Equal("She was running late for the [run]", new Highlighter("[", "]").GetBestFragment("She was running late for the run", query));
        Assert.Equal("She was running late for the [run]", new HybridHighlighter("[", "]").GetBestFragment("She was running late for the run", query));
        Assert.Equal("She was running late for the [run]", new TermVectorHighlighter("[", "]").GetBestFragment("She was running late for the run", query));
    }

    [Fact(DisplayName = "Highlight: given terms are marked as written and in the form of the index")]
    public void GivenTerms_AreMarkedAsWrittenAndAnalysed()
    {
        var highlighter = new Highlighter("[", "]", AnalyserFactory.Create("en"));

        Assert.Equal("[Running] and a run", highlighter.GetBestFragment("Running and a run", new HashSet<string> { "running" }));
        Assert.Equal("[Running] and a [run]", highlighter.GetBestFragment("Running and a run", new HashSet<string> { "RUN" }));
    }

    [Fact(DisplayName = "Highlight: a long text gives the part with the most matches")]
    public void LongText_GivesThePartWithTheMostMatches()
    {
        string text = "A house. " + string.Concat(Enumerable.Repeat("Nothing to see in York. ", 40)) + "Houses and housing near the house. " + string.Concat(Enumerable.Repeat("Nothing to see in Bath. ", 40));
        var highlighter = new Highlighter("[", "]", AnalyserFactory.Create("en"));

        string snippet = highlighter.GetBestFragment(text, new TermQuery("body", "hous"), maxSnippetLength: 60);

        Assert.Contains("[Houses] and [housing] near the [house].", snippet);
        Assert.StartsWith("...", snippet);
        Assert.EndsWith("...", snippet);
    }

    [Theory(DisplayName = "Highlight: several threads can use one highlighter, whatever its analyser keeps")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneHighlighter_ManyThreads(bool canBeCopied)
    {
        // Both keep the text they are working on, and break when two threads use one instance.
        IAnalyser analyser = canBeCopied ? new StandardAnalyser() : new SingleThreadAnalyser();
        var highlighter = new Highlighter("[", "]", analyser);
        CancellationToken token = TestContext.Current.CancellationToken;

        await Parallel.ForAsync(0, 2000, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token }, (i, _) =>
        {
            string filler = string.Concat(Enumerable.Repeat("Leeds ", i % 30));
            Assert.Equal($"{filler}[York{i}] Bath", highlighter.GetBestFragment($"{filler}York{i} Bath", new TermQuery("body", $"york{i}"), null, 1000));
            return ValueTask.CompletedTask;
        });
    }

    [Fact(DisplayName = "Highlight: an analyser that fails once can be used again")]
    public void FailedAnalysis_DoesNotBreakTheHighlighter()
    {
        var highlighter = new Highlighter("[", "]", new SingleThreadAnalyser());

        Assert.Throws<InvalidDataException>(() => highlighter.GetBestFragment("fail York", new TermQuery("body", "york")));
        Assert.Equal("[York]", highlighter.GetBestFragment("York", new TermQuery("body", "york")));
    }

    private static string Describe(Query query) => query switch
    {
        PrefixQuery prefix => prefix.Prefix + "*",
        WildcardQuery wildcard => wildcard.Pattern,
        FuzzyQuery fuzzy => fuzzy.Term + "~1",
        _ => ((TermQuery)query).Term,
    };

    private MMapDirectory Index(string[] texts, string language)
    {
        var directory = new MMapDirectory(_root);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = LexiconFixtures.CreateAnalyser(language), StoreTermVectors = true });
        foreach (string text in texts)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", text, stored: true, boost: 1, indexOptions: FieldIndexOptions.DocsAndFreqsAndPositionsAndOffsets));
            writer.AddDocument(document);
        }
        writer.Commit();
        return directory;
    }

    private static List<TermVectorEntry> VectorsWithoutOffsets(IAnalyser analyser, string text)
    {
        var sink = new MaterialisingTokenSink();
        analyser.Analyse(text, sink);
        return [.. sink.Tokens.Select(static (token, position) => (token.Text, position)).GroupBy(static token => token.Text)
            .Select(static group => new TermVectorEntry(group.Key, group.Count(), [.. group.Select(static token => token.position)], null, null, null))];
    }

    /// <summary>Keeps state between calls and offers no copies, as a custom analyser may do.</summary>
    private sealed class SingleThreadAnalyser : IAnalyser
    {
        private readonly List<(string Word, int Start)> _words = [];
        private int _active;

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            if (Interlocked.Exchange(ref _active, 1) != 0)
                throw new InvalidOperationException("Two threads used one analyser.");
            try
            {
                _words.Clear();
                int start = 0;
                foreach (string word in input.ToString().Split(' '))
                {
                    if (word == "fail")
                        throw new InvalidDataException("This text cannot be analysed.");
                    _words.Add((word, start));
                    start += word.Length + 1;
                }
                foreach (var (word, at) in _words)
                    sink.Add(word.ToLowerInvariant(), at, at + word.Length);
            }
            finally
            {
                Volatile.Write(ref _active, 0);
            }
        }
    }
}
