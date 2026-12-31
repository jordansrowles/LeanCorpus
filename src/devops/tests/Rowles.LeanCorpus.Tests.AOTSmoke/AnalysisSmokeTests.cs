using Rowles.LeanCorpus.Linq;
using System.Linq;
using Xunit;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Stemmers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Document.Json;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Tests.AOTSmoke;

public class AnalysisSmokeTests
{
    [Fact]
    public void Supplementary_scalars_survive_tokenisation_and_filters()
    {
        var sink = new MaterialisingTokenSink();
        new LetterTokeniser().Tokenise("A\U00010400B", sink);
        Assert.Equal("A\U00010400B", Assert.Single(sink.Tokens).Text);
        sink.Tokens.Clear();
        new DecimalDigitFilter().Apply("\U000104A3", 0, 2, Token.DefaultType, 1, null, sink);
        Assert.Equal("3", Assert.Single(sink.Tokens).Text);
        Assert.Equal(2, sink.Tokens[0].EndOffset);
        sink.Tokens.Clear();
        new TextFoldingFilter(TextFolding.AccentsOnly).Apply("é\U000101FD", 0, 4, Token.DefaultType, 1, null, sink);
        Assert.Equal("e", Assert.Single(sink.Tokens).Text);
    }

    #region Tokeniser smoke

    [Fact]
    public void IcuTokeniser_Parameterless()
    {
        var tokeniser = new IcuTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("Hello, world!", sink);
        Assert.Equal("Hello|world", sink.Words);
    }

    [Fact]
    public void IcuTokeniser_EmptyInput()
    {
        var tokeniser = new IcuTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("", sink);
        Assert.Equal("", sink.Words);
    }

    [Fact]
    public void IcuTokeniser_MixedScripts()
    {
        var tokeniser = new IcuTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("hello привет", sink);
        Assert.Equal("hello|привет", sink.Words);
    }

    [Fact]
    public void IcuTokeniser_Numbers()
    {
        var tokeniser = new IcuTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("123 456", sink);
        Assert.Equal("123|456", sink.Words);
        Assert.Equal("number|number", sink.Types);
    }

    [Fact]
    public void IcuTokeniser_WithThaiTokeniser()
    {
        var thaiLexicon = new[] { "กา", "กาแฟ", "สวัสดี", "hello" };
        var thaiTokeniser = new ThaiTokeniser(thaiLexicon);
        var tokeniser = new IcuTokeniser(thaiTokeniser);
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("สวัสดีกาแฟ hello", sink);
        Assert.Equal("สวัสดี|กาแฟ|hello", sink.Words);
    }

    [Fact]
    public void KeywordTokeniser_NormalInput()
    {
        var tokeniser = new KeywordTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("hello world", sink);
        Assert.Equal("hello world", sink.Words);
    }

    [Fact]
    public void KeywordTokeniser_EmptyInput()
    {
        var tokeniser = new KeywordTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("", sink);
        Assert.Equal("", sink.Words);
    }

    [Fact]
    public void KeywordTokeniser_WhitespaceOnly()
    {
        var tokeniser = new KeywordTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("   ", sink);
        Assert.Equal("   ", sink.Words);
    }

    [Fact]
    public void KeywordTokeniser_LongInput()
    {
        var tokeniser = new KeywordTokeniser();
        var sink = new CapturingTokenSink();
        var longInput = new string('x', 200);
        tokeniser.Tokenise(longInput, sink);
        Assert.Equal(longInput, sink.Words);
    }

    [Fact]
    public void ThaiTokeniser_LongestMatch()
    {
        var thaiLexicon = new[] { "กา", "กาแฟ" };
        var tokeniser = new ThaiTokeniser(thaiLexicon);
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("กาแฟ", sink);
        Assert.Equal("กาแฟ", sink.Words);
        Assert.Equal(ThaiTokeniser.ThaiType, sink.Types);
    }

    [Fact]
    public void ThaiTokeniser_UnknownGraphemes()
    {
        var thaiLexicon = new[] { "กา" };
        var tokeniser = new ThaiTokeniser(thaiLexicon);
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("\u0E01\u0E02", sink);
        Assert.Equal("\u0E01|\u0E02", sink.Words);
    }

    [Fact]
    public void ThaiTokeniser_EmptyInput()
    {
        var thaiLexicon = new[] { "กา" };
        var tokeniser = new ThaiTokeniser(thaiLexicon);
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("", sink);
        Assert.Equal("", sink.Words);
    }

    [Fact]
    public void ThaiTokeniser_MixedThaiAndLatin()
    {
        var thaiLexicon = new[] { "กาแฟ", "hello", "world" };
        var tokeniser = new ThaiTokeniser(thaiLexicon);
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("hello กาแฟ world", sink);
        Assert.Equal("hello|กาแฟ|world", sink.Words);
    }

    [Fact]
    public void UrlEmailTokeniser_Url()
    {
        var tokeniser = new UrlEmailTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("https://example.com/path", sink);
        Assert.Equal("https://example.com/path", sink.Words);
        Assert.Equal(UrlEmailTokeniser.UrlType, sink.Types);
    }

    [Fact]
    public void UrlEmailTokeniser_Email()
    {
        var tokeniser = new UrlEmailTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("user@example.com", sink);
        Assert.Equal("user@example.com", sink.Words);
        Assert.Equal(UrlEmailTokeniser.EmailType, sink.Types);
    }

    [Fact]
    public void UrlEmailTokeniser_Hashtag()
    {
        var tokeniser = new UrlEmailTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("#hello", sink);
        Assert.Equal("#hello", sink.Words);
        Assert.Equal(UrlEmailTokeniser.HashtagType, sink.Types);
    }

    [Fact]
    public void UrlEmailTokeniser_Mention()
    {
        var tokeniser = new UrlEmailTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("@user", sink);
        Assert.Equal("@user", sink.Words);
        Assert.Equal(UrlEmailTokeniser.MentionType, sink.Types);
    }

    [Fact]
    public void UrlEmailTokeniser_MixedContent()
    {
        var tokeniser = new UrlEmailTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("visit https://a.com or email x@y.com #tag", sink);
        Assert.Equal("visit|https://a.com|or|email|x@y.com|#tag", sink.Words);
        Assert.Equal($"{Token.DefaultType}|{UrlEmailTokeniser.UrlType}|{Token.DefaultType}|{Token.DefaultType}|{UrlEmailTokeniser.EmailType}|{UrlEmailTokeniser.HashtagType}", sink.Types);
    }

    [Fact]
    public void UrlEmailTokeniser_EmptyInput()
    {
        var tokeniser = new UrlEmailTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("", sink);
        Assert.Equal("", sink.Words);
    }

    [Fact]
    public void UrlEmailTokeniser_WithThaiTokeniser()
    {
        var thaiLexicon = new[] { "กาแฟ" };
        var thaiTokeniser = new ThaiTokeniser(thaiLexicon);
        var tokeniser = new UrlEmailTokeniser(thaiTokeniser);
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("https://a.com กาแฟกาแฟ", sink);
        Assert.Equal("https://a.com|กาแฟ|กาแฟ", sink.Words);
    }

    [Fact]
    public void MediaWikiTokeniser_Heading()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("== Hello ==", sink);
        Assert.Equal("Hello", sink.Words);
        Assert.Equal(MediaWikiTokeniser.HeadingType, sink.Types);
    }

    [Fact]
    public void MediaWikiTokeniser_Bold()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("'''bold text'''", sink);
        Assert.Equal("bold|text", sink.Words);
        Assert.Equal($"{MediaWikiTokeniser.BoldType}|{MediaWikiTokeniser.BoldType}", sink.Types);
    }

    [Fact]
    public void MediaWikiTokeniser_Italic()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("''italic text''", sink);
        Assert.Equal("italic|text", sink.Words);
        Assert.Equal($"{MediaWikiTokeniser.ItalicType}|{MediaWikiTokeniser.ItalicType}", sink.Types);
    }

    [Fact]
    public void MediaWikiTokeniser_InternalLink()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("[[Page]]", sink);
        Assert.Equal("Page", sink.Words);
        Assert.Equal(MediaWikiTokeniser.InternalLinkType, sink.Types);
    }

    [Fact]
    public void MediaWikiTokeniser_PipedLink()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("[[Page|Label Here]]", sink);
        Assert.Equal("Label|Here", sink.Words);
        Assert.Equal($"{MediaWikiTokeniser.InternalLinkType}|{MediaWikiTokeniser.InternalLinkType}", sink.Types);
    }

    [Fact]
    public void MediaWikiTokeniser_ExternalLink()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("[https://example.com label]", sink);
        Assert.Equal("https://example.com|label", sink.Words);
        Assert.Equal($"{MediaWikiTokeniser.ExternalLinkType}|{MediaWikiTokeniser.ExternalLinkType}", sink.Types);
    }

    [Fact]
    public void MediaWikiTokeniser_Category()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("[[Category:Science]]", sink);
        Assert.Equal("Science", sink.Words);
        Assert.Equal(MediaWikiTokeniser.CategoryType, sink.Types);
    }

    [Fact]
    public void MediaWikiTokeniser_Citation()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("<ref>Author, 2025</ref>", sink);
        Assert.Equal("Author|2025", sink.Words);
        Assert.Equal($"{MediaWikiTokeniser.CitationType}|{MediaWikiTokeniser.CitationType}", sink.Types);
    }

    [Fact]
    public void MediaWikiTokeniser_MixedMarkup()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("Some '''bold''' and [[Link]] text.", sink);
        Assert.Equal("Some|bold|and|Link|text", sink.Words);
        Assert.Equal($"{Token.DefaultType}|{MediaWikiTokeniser.BoldType}|{Token.DefaultType}|{MediaWikiTokeniser.InternalLinkType}|{Token.DefaultType}", sink.Types);
    }

    [Fact]
    public void MediaWikiTokeniser_EmptyInput()
    {
        var tokeniser = new MediaWikiTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("", sink);
        Assert.Equal("", sink.Words);
    }

    #endregion

    #region Filter smoke

    [Fact]
    public void PatternReplaceFilter_Regex()
    {
        var filter = new PatternReplaceFilter("[0-9]+", "#");
        var sink = new MaterialisingTokenSink();
        filter.Apply("call12345now".AsSpan(), 0, 12, Token.DefaultType, 1, null, sink);
        Assert.True(sink.Tokens.Count == 1 && sink.Tokens[0].Text == "call#now",
            $"PatternReplaceFilter expected 'call#now', got '{(sink.Tokens.Count > 0 ? sink.Tokens[0].Text : "null")}'");
    }

    [Fact]
    public void PatternReplaceFilter_CompiledRegex()
    {
        var regex = new System.Text.RegularExpressions.Regex(@"\s+",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            System.TimeSpan.FromSeconds(1));
        var filter = new PatternReplaceFilter(regex, "-");
        var sink = new MaterialisingTokenSink();
        filter.Apply("hello world".AsSpan(), 0, 11, Token.DefaultType, 1, null, sink);
        Assert.True(sink.Tokens.Count == 1 && sink.Tokens[0].Text == "hello-world",
            "PatternReplaceFilter(Regex) expected 'hello-world'");
    }

    [Fact]
    public void PatternReplaceCharFilter()
    {
        var filter = new PatternReplaceCharFilter(@"\d+", "#");
        var result = filter.Filter("abc123def456".AsSpan()).Text;
        Assert.True(result == "abc#def#",
            $"PatternReplaceCharFilter expected 'abc#def#', got '{result}'");
    }

    [Fact]
    public void SynonymGraphFilter()
    {
        var map = new SynonymMap();
        map.Add("quick brown", ["fast", "brown"]);
        map.Add("lazy", ["idle"]);
        var analyser = new Analyser(
            new Tokeniser(),
            new LowercaseFilter(),
            new SynonymGraphFilter(map));
        var sink = new CapturingTokenSink();
        analyser.Analyse("the quick brown fox", sink);
        Assert.Equal("the|quick|fast|brown|brown|fox", sink.Words);
    }

    [Fact]
    public void HunspellStemFilter()
    {
        var aff = "SET UTF-8\nTRY abcdefghijklmnopqrstuvwxyz\n\nPFX A Y 1\nPFX A 0 re .\n\nSFX B Y 1\nSFX B 0 ing .\n";
        var dic = "3\nrun/B\nwalk/B\njump/B\n";
        var dict = HunspellDictionary.Parse(aff, dic, maxGeneratedFormsPerEntry: 64);

        var filter = new HunspellStemFilter(dict!);
        var sink = new CapturingTokenSink();
        filter.Apply("jumping".AsSpan(), 0, 7, Token.DefaultType, 1, null, sink);
        Assert.Equal("jump", sink.Words);
    }

    [Fact]
    public void ShingleFilter()
    {
        var shingle = new ShingleFilter(minShingleSize: 2, maxShingleSize: 3, outputUnigrams: false);
        var sink = new CapturingTokenSink();
        shingle.Apply("the".AsSpan(), 0, 3, Token.DefaultType, 1, null, sink);
        shingle.Apply("quick".AsSpan(), 4, 9, Token.DefaultType, 1, null, sink);
        shingle.Apply("brown".AsSpan(), 10, 15, Token.DefaultType, 1, null, sink);
        ((ISpanTokenFilter)shingle).Finish(sink);
        Assert.Equal("the quick|the quick brown|quick brown", sink.Words);
    }

    [Fact]
    public void WordDelimiterFilter()
    {
        var wdf = new WordDelimiterFilter();
        var sink = new CapturingTokenSink();
        wdf.Apply("Wi-Fi".AsSpan(), 0, 5, Token.DefaultType, 1, null, sink);
        Assert.Equal("Wi|Fi", sink.Words);
    }

    [Fact]
    public void LowercaseFilter()
    {
        var lc = new LowercaseFilter();
        var sink = new CapturingTokenSink();
        lc.Apply("HELLO".AsSpan(), 0, 5, Token.DefaultType, 1, null, sink);
        Assert.Equal("hello", sink.Words);
    }

    [Fact]
    public void ClassicFilter()
    {
        var cf = new ClassicFilter();
        var sink = new CapturingTokenSink();
        cf.Apply("U.S.A.".AsSpan(), 0, 6, Token.DefaultType, 1, null, sink);
        cf.Apply("dog's".AsSpan(), 7, 12, Token.DefaultType, 1, null, sink);
        Assert.Equal("USA|dog", sink.Words);
    }

    [Fact]
    public void StopWordFilter()
    {
        var sw = new StopWordFilter(StopWords.English);
        var sink = new CapturingTokenSink();
        sw.Apply("the".AsSpan(), 0, 3, Token.DefaultType, 1, null, sink);
        sw.Apply("quick".AsSpan(), 4, 9, Token.DefaultType, 1, null, sink);
        Assert.Equal("quick", sink.Words);
    }

    [Fact]
    public void CommonGramsFilter()
    {
        var words = System.Collections.Frozen.FrozenSet.ToFrozenSet(["of", "in"]);
        var cg = new CommonGramsFilter(words);
        var sink = new CapturingTokenSink();
        cg.Apply("of".AsSpan(), 0, 2, Token.DefaultType, 1, null, sink);
        cg.Apply("in".AsSpan(), 3, 5, Token.DefaultType, 1, null, sink);
        cg.Finish(sink);
        Assert.Equal("of|of_in|in", sink.Words);
    }

    [Fact]
    public void KeepWordFilter()
    {
        var words = System.Collections.Frozen.FrozenSet.ToFrozenSet(["keep"]);
        var kw = new KeepWordFilter(words);
        var sink = new CapturingTokenSink();
        kw.Apply("keep".AsSpan(), 0, 4, Token.DefaultType, 1, null, sink);
        kw.Apply("drop".AsSpan(), 0, 4, Token.DefaultType, 1, null, sink);
        Assert.Equal("keep", sink.Words);
    }

    [Fact]
    public void LengthFilter()
    {
        var lf = new LengthFilter(minLength: 3, maxLength: 5);
        var sink = new CapturingTokenSink();
        lf.Apply("hi".AsSpan(), 0, 2, Token.DefaultType, 1, null, sink);
        lf.Apply("hello".AsSpan(), 0, 5, Token.DefaultType, 1, null, sink);
        lf.Apply("greetings".AsSpan(), 0, 9, Token.DefaultType, 1, null, sink);
        Assert.Equal("hello", sink.Words);
    }

    [Fact]
    public void LimitTokenCountFilter()
    {
        var lt = new LimitTokenCountFilter(maxTokenCount: 2);
        var sink = new CapturingTokenSink();
        lt.Apply("a".AsSpan(), 0, 1, Token.DefaultType, 1, null, sink);
        lt.Apply("b".AsSpan(), 0, 1, Token.DefaultType, 1, null, sink);
        lt.Apply("c".AsSpan(), 0, 1, Token.DefaultType, 1, null, sink);
        Assert.Equal("a|b", sink.Words);
    }

    [Fact]
    public void ReverseStringFilter()
    {
        var rs = new ReverseStringFilter();
        var sink = new CapturingTokenSink();
        rs.Apply("abc".AsSpan(), 0, 3, Token.DefaultType, 1, null, sink);
        Assert.Equal("cba", sink.Words);
    }

    [Fact]
    public void ElisionFilter()
    {
        var elision = new ElisionFilter(["l", "d"]);
        var sink = new CapturingTokenSink();
        elision.Apply("l'avion".AsSpan(), 0, 7, Token.DefaultType, 1, null, sink);
        Assert.Equal("avion", sink.Words);
    }

    [Fact]
    public void KeywordMarkerFilter()
    {
        var km = new KeywordMarkerFilter(["running"]);
        var sink = new CapturingTokenSink();
        var stemmer = new PorterStemmerFilter(km);
        stemmer.Apply("running".AsSpan(), 0, 7, Token.DefaultType, 1, null, sink);
        stemmer.Apply("jumping".AsSpan(), 8, 15, Token.DefaultType, 1, null, sink);
        Assert.Equal("running|jump", sink.Words);
    }

    [Fact]
    public void TruncateTokenFilter()
    {
        var tt = new TruncateTokenFilter(3);
        var sink = new CapturingTokenSink();
        tt.Apply("abcdef".AsSpan(), 0, 6, Token.DefaultType, 1, null, sink);
        Assert.Equal("abc", sink.Words);
    }

    [Fact]
    public void TypeTokenFilter()
    {
        var tt = new TypeTokenFilter(["keepme"]);
        var sink = new CapturingTokenSink();
        tt.Apply("kept".AsSpan(), 0, 4, "keepme", 1, null, sink);
        tt.Apply("left".AsSpan(), 0, 4, "dropme", 1, null, sink);
        Assert.Equal("kept", sink.Words);
    }

    [Fact]
    public void FlattenGraphFilter()
    {
        var fg = new FlattenGraphFilter();
        var sink = new CapturingTokenSink();
        fg.Apply("a".AsSpan(), 0, 1, Token.DefaultType, 1, null, sink);
        fg.Apply("b".AsSpan(), 0, 1, Token.DefaultType, 0, null, sink);
        fg.Finish(sink);
        Assert.Equal("a|b", sink.Words);
    }

    [Fact]
    public void HyphenatedWordsFilter_Constructor()
    {
        var hw = new HyphenatedWordsFilter();
        Assert.True(hw is not null, "HyphenatedWordsFilter constructor failed");
    }

    [Fact]
    public void DecimalDigitFilter()
    {
        var dd = new DecimalDigitFilter();
        var sink = new MaterialisingTokenSink();
        dd.Apply("\u0661\u0662\u0663".AsSpan(), 0, 3, Token.DefaultType, 1, null, sink);
        Assert.True(sink.Tokens.Count == 1 && sink.Tokens[0].Text == "123",
            $"DecimalDigitFilter expected '123', got '{(sink.Tokens.Count > 0 ? sink.Tokens[0].Text : "null")}'");
        // Every decimal digit of every script.
        char[] digits = [.. Enumerable.Range(0, 0x10000).Select(static value => (char)value)
            .Where(static value => char.GetUnicodeCategory(value) == System.Globalization.UnicodeCategory.DecimalDigitNumber)];
        Assert.True(digits.Length > 300);
        sink.Tokens.Clear();
        dd.Apply(digits, 0, digits.Length, Token.DefaultType, 1, null, sink);
        Assert.Equal(string.Concat(digits.Select(static digit => (int)char.GetNumericValue(digit))), Assert.Single(sink.Tokens).Text);
    }

    [Fact]
    public void TextFolding_UsesItsOwnTables()
    {
        Assert.Equal("Cafe λογοσ Strasse", TextFolding.General.Fold("Café λόγος Straße"));
        Assert.Equal("cafe", TextFolding.General.Fold("cafe\u0301"));
        Assert.Equal("ガス कुल", TextFolding.General.Fold("ｶﾞｽ कुल"));
        Assert.Equal("Muller", TextFolding.German.Fold("Mueller"));
        Assert.Equal("ano año", TextFolding.General.Fold("año") + " " + TextFolding.Spanish.Fold("año"));
        var sink = new CapturingTokenSink();
        new TextFoldingFilter().Apply("İstanbul", 0, 8, Token.DefaultType, 1, null, sink);
        Assert.Equal("Istanbul", sink.Words);
    }

    [Fact]
    public void TextFoldingFilter_AccentsOnly()
    {
        var af = new TextFoldingFilter(TextFolding.AccentsOnly);
        var sink = new CapturingTokenSink();
        af.Apply("caf\u00E9".AsSpan(), 0, 4, Token.DefaultType, 1, null, sink);
        Assert.Equal("cafe", sink.Words);
    }

    [Fact]
    public void StemTokenFilter_WithEnglishStemmer()
    {
        var stemmer = new EnglishStemmer();
        var stf = new StemTokenFilter(stemmer);
        var sink = new CapturingTokenSink();
        stf.Apply("running".AsSpan(), 0, 7, Token.DefaultType, 1, null, sink);
        Assert.Equal("run", sink.Words);
    }

    // Issue #122: the generated Snowball 3.2.0 ports under Native AOT. Expected stems are from
    // Snowball's C stemwords, not from the code under test.
    [Fact]
    public void SnowballPorts_MatchTheReferenceUnderAot()
    {
        (ISpanStemmer Stemmer, string Word, string Stem)[] cases =
        [
            (new EnglishStemmer(), "generously", "generous"),
            (new FrenchStemmer(), "continuellement", "continuel"),
            (new GermanStemmer(), "kürbisse", "kurbiss"),
            (new GermanStemmer(), "ßßßß", "ssssssss"),
            (new SpanishStemmer(), "chicharrones", "chicharron"),
            (new ItalianStemmer(), "abbandonata", "abbandon"),
            (new PortugueseStemmer(), "quilométricas", "quilométr"),
            (new DutchStemmer(), "lichamelijke", "lichamelijk"),
            (new RussianStemmer(), "вселенная", "вселен"),
            (new ArabicStemmer(), "الكتاب", "كتاب"),
            (new GreekStemmer(), "άνθρωποι", "ανθρωπ"),
            (new CzechStemmer(), "knihami", "knih"),
            (new PolishStemmer(), "domów", "dom"),
            (new HungarianStemmer(), "könyveket", "könyv"),
            (new RomanianStemmer(), "oraşului", "oraș"),
            (new SwedishStemmer(), "flickorna", "flick"),
            (new DanishStemmer(), "drengene", "dreng"),
            (new NorwegianStemmer(), "guttene", "gutt"),
            (new FinnishStemmer(), "talossa", "talo"),
        ];
        var buffer = new char[64];
        foreach (var (stemmer, word, stem) in cases)
        {
            int length = stemmer.Stem(word, buffer);
            Assert.True(length >= 0 && new string(buffer, 0, length) == stem,
                $"{stemmer.GetType().Name}: '{word}' expected '{stem}', got '{(length < 0 ? "-1" : new string(buffer, 0, length))}'");
        }

        Assert.Equal("rowles-analysis/de/3.2.0", AnalyserFactory.GetDefaultAnalysisId("de-AT"));
        var exact = new CollectingTokenSink();
        AnalyserFactory.Create("de", stemmer: null).Analyse("Tomaten vom Markt", exact);
        Assert.True(exact.Terms.SequenceEqual(["tomaten", "markt"]), string.Join(",", exact.Terms));
    }

    private sealed class CollectingTokenSink : ISpanTokenSink
    {
        public List<string> Terms { get; } = [];

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, byte[]? payload)
            => Terms.Add(text.ToString());
    }

    [Fact]
    public void MetaphoneFilter()
    {
        var mf = new MetaphoneFilter();
        var sink = new CapturingTokenSink();
        mf.Apply("smith".AsSpan(), 0, 5, Token.DefaultType, 1, null, sink);
        Assert.Equal("smith|SM0", sink.Words);
    }

    [Fact]
    public void PhoneticAlternatesFilter()
    {
        var pa = new PhoneticAlternatesFilter(maxExpansions: 3);
        var sink = new CapturingTokenSink();
        pa.Apply("meier".AsSpan(), 0, 5, Token.DefaultType, 1, null, sink);
        Assert.Equal("meier", sink.Tokens[0].Text);
        Assert.InRange(sink.Tokens.Count, 2, 4);
        Assert.All(sink.Tokens.Skip(1), static token => Assert.Equal((0, 0, 5), (token.PositionIncrement, token.StartOffset, token.EndOffset)));
    }

    [Fact]
    public void CachingTokenFilter()
    {
        var caching = new CachingTokenFilter();
        var analyser = new Analyser(new Tokeniser(), new LowercaseFilter(), caching);
        var sink = new CapturingTokenSink();
        analyser.Analyse("HELLO WORLD", sink);
        Assert.Equal("hello|world", sink.Words);
        Assert.Equal(["hello", "world"], caching.Tokens.Select(static token => token.Text));
    }

    #endregion

    #region Stemmer smoke

    [Fact]
    public void KStemLexicon_FromWords()
    {
        var lexicon = KStemLexicon.From(["run", "walk", "jump", "swim"]);
        Assert.True(lexicon.Contains("walk"), "KStemLexicon should contain 'walk'");
        Assert.True(!lexicon.Contains("flying"), "KStemLexicon should not contain 'flying'");
        Assert.True(lexicon.ContainsPreLowered("run"), "KStemLexicon.ContainsPreLowered should find 'run'");
        Assert.True(lexicon.Contains("JUMP".AsSpan()), "KStemLexicon span lookup should find 'JUMP'");
        foreach (string word in new[] { "run", "walk", "jump", "swim" })
        {
            Assert.True(lexicon.Contains(word), word);
            Assert.True(lexicon.ContainsPreLowered(word), word);
            Assert.True(lexicon.Contains(word.AsSpan()), word);
        }
    }

    [Fact]
    public void KStemmer_ViaStemTokenFilter()
    {
        var lexicon = KStemLexicon.From(["walk", "jump"]);
        var kstemmer = new KStemmer(lexicon);
        var filter = new StemTokenFilter(kstemmer);
        var sink = new CapturingTokenSink();
        filter.Apply("jumped".AsSpan(), 0, 6, Token.DefaultType, 1, null, sink);
        Assert.Equal("jump", sink.Words);
    }

    [Fact]
    public void PorterStemmerFilter()
    {
        var porter = new PorterStemmerFilter();
        var sink = new CapturingTokenSink();
        porter.Apply("running".AsSpan(), 0, 7, Token.DefaultType, 1, null, sink);
        Assert.Equal("run", sink.Words);
    }

    #endregion

    #region Analyser factory smoke

    [Fact]
    public void AnalyserFactory_CreatesAllSupportedLanguages()
    {
        Assert.Equal("ar cs da de el en es fi fr hu it ja km ko lo my nl no pl pt ro ru sk sv th zh", string.Join(' ', AnalyserFactory.SupportedLanguages.Order(StringComparer.Ordinal)));
        foreach (var lang in AnalyserFactory.SupportedLanguages)
        {
            try
            {
                var analyser = lang == "zh"
                    ? AnalyserFactory.CreateWithLexicon(lang, LanguageLexicon.FromStream("zh",
                        static () => new System.IO.MemoryStream("猫 1\n"u8.ToArray()), "aot-zh-fixture"))
                    : AnalyserFactory.Create(lang);
                Assert.True(analyser is not null, $"AnalyserFactory.Create('{lang}') returned null");
            }
            catch (NotSupportedException)
            {
                Assert.Fail($"AnalyserFactory.Create('{lang}') threw NotSupportedException unexpectedly");
            }
        }
    }

    #endregion

    #region Custom analyser smoke

    [Fact]
    public void StandardAnalyser()
    {
        var analyser = new StandardAnalyser();
        var sink = new CapturingTokenSink();
        analyser.Analyse("The quick brown fox jumps over the lazy dog.", sink);
        Assert.Equal("quick|brown|fox|jumps|over|lazy|dog", sink.Words);
    }

    [Fact]
    public void SimpleAnalyser()
    {
        var analyser = new SimpleAnalyser();
        var sink = new CapturingTokenSink();
        analyser.Analyse("Hello World", sink);
        Assert.Equal("hello|world", sink.Words);
    }

    [Fact]
    public void WhitespaceAnalyser()
    {
        var analyser = new WhitespaceAnalyser();
        var sink = new CapturingTokenSink();
        analyser.Analyse("Hello  world!", sink);
        Assert.Equal("Hello|world!", sink.Words);
    }

    [Fact]
    public void KeywordAnalyser()
    {
        var analyser = new KeywordAnalyser();
        var sink = new CapturingTokenSink();
        analyser.Analyse("entire field as one token", sink);
        Assert.Equal("entire field as one token", sink.Words);
    }

    [Fact]
    public void StemmedAnalyser()
    {
        var analyser = new StemmedAnalyser();
        var sink = new CapturingTokenSink();
        analyser.Analyse("running jumped walking", sink);
        Assert.Equal("run|jump|walk", sink.Words);
    }

    [Fact]
    public void StemmerAnalyser()
    {
        var analyser = new StemmerAnalyser(new EnglishStemmer());
        var sink = new CapturingTokenSink();
        analyser.Analyse("cats dogs running", sink);
        Assert.Equal("cat|dog|run", sink.Words);
    }

    [Fact]
    public void LanguageAnalyser_English()
    {
        var analyser = new LanguageAnalyser(
            new Tokeniser(),
            StopWords.English,
            new EnglishStemmer());
        var sink = new CapturingTokenSink();
        analyser.Analyse("The cats were running quickly", sink);
        Assert.Equal("cat|were|run|quick", sink.Words);
    }

    [Fact]
    public void LanguageAnalyser_Cjk()
    {
        var analyser = new LanguageAnalyser(
            new CJKBigramTokeniser(),
            StopWords.Chinese,
            stemmer: null);
        var sink = new CapturingTokenSink();
        analyser.Analyse("\u4F60\u597D\u4E16\u754C", sink);
        Assert.Equal("\u4F60\u597D|\u597D\u4E16|\u4E16\u754C", sink.Words);
    }

    [Fact]
    public void IcuAnalyser()
    {
        var analyser = new IcuAnalyser();
        var sink = new CapturingTokenSink();
        analyser.Analyse("Hello world — testing ICU tokenisation.", sink);
        Assert.Equal("hello|world|testing|icu|tokenisation", sink.Words);
    }

    #endregion

    #region JsonDocumentMapper smoke

    [Fact]
    public void JsonMapper_FromJsonString_Flat()
    {
        var doc = JsonDocumentMapper.FromJsonString(
            """{"id":"abc","title":"Hello","price":9.99}""");
        Assert.True(doc.GetField("id") is not null, "JsonDocumentMapper: id field missing");
        Assert.True(doc.GetField("title") is not null, "JsonDocumentMapper: title field missing");
        Assert.True(doc.GetField("price") is not null, "JsonDocumentMapper: price field missing");
        Assert.Equal(["id=abc", "title=Hello", "price=9.99"], Values(doc));
    }

    [Fact]
    public void JsonMapper_FromJsonString_Nested()
    {
        var doc = JsonDocumentMapper.FromJsonString(
            """{"a":{"b":"nested"}}""");
        Assert.True(doc.GetField("a.b") is not null, "JsonDocumentMapper: nested a.b field missing");
        Assert.Equal(["a.b=nested"], Values(doc));
    }

    [Fact]
    public void JsonMapper_FromJsonString_Array()
    {
        var doc = JsonDocumentMapper.FromJsonString(
            """{"tags":["alpha","beta"]}""");
        Assert.Equal(["alpha", "beta"], doc.GetFields("tags").Select(static field => Assert.IsType<StringField>(field).Value));
    }

    [Fact]
    public void JsonMapper_FromJsonString_Empty()
    {
        var doc = JsonDocumentMapper.FromJsonString("{}");
        Assert.True(doc is not null, "JsonDocumentMapper: empty object produced null document");
        Assert.Empty(doc!.Fields);
    }

    [Fact]
    public void JsonMapper_FromJson_CustomOptions()
    {
        using var jsonDoc = System.Text.Json.JsonDocument.Parse("""{"x":{"y":1}}""");
        var options = new JsonMappingOptions
        {
            FieldNameSeparator = "_",
            MaxDepth = 5,
        };
        var doc = JsonDocumentMapper.FromJson(jsonDoc.RootElement, options);
        Assert.True(doc.GetField("x_y") is not null,
            "JsonDocumentMapper: custom separator field 'x_y' missing");
        Assert.Equal(["x_y=1"], Values(doc));
        Assert.Throws<InvalidOperationException>(() => JsonDocumentMapper.FromJson(jsonDoc.RootElement, new JsonMappingOptions { MaxDepth = 1 }));
    }

    #endregion

    #region Telemetry smoke

    [Fact]
    public void NullMetricsCollector_AllOpsAreNoOps()
    {
        var m = NullMetricsCollector.Instance;
        m.RecordSearchLatency(System.TimeSpan.FromMilliseconds(12));
        m.RecordCacheHit();
        m.RecordCacheMiss();
        m.RecordFlush(System.TimeSpan.FromMilliseconds(1));
        m.RecordMerge(System.TimeSpan.FromMilliseconds(2), 1);
        m.RecordCommit(System.TimeSpan.FromMilliseconds(3));
        var snap = m.GetSnapshot();
        Assert.Equal((0L, 0L, 0L, 0L), (snap.SearchCount, snap.CacheHits, snap.CacheMisses, snap.FlushCount));
    }

    [Fact]
    public void DefaultMetricsCollector_TracksCounts()
    {
        var m = new DefaultMetricsCollector();
        m.RecordSearchLatency(System.TimeSpan.FromMilliseconds(5));
        m.RecordCacheHit();
        m.RecordCacheHit();
        m.RecordCacheMiss();
        var snap = m.GetSnapshot();
        Assert.True(snap.SearchCount == 1,
            $"DefaultMetricsCollector: SearchCount expected 1, got {snap.SearchCount}");
        Assert.True(snap.CacheHits == 2,
            $"DefaultMetricsCollector: CacheHits expected 2, got {snap.CacheHits}");
        Assert.True(snap.CacheMisses == 1,
            $"DefaultMetricsCollector: CacheMisses expected 1, got {snap.CacheMisses}");
        m.RecordFlush(System.TimeSpan.FromMilliseconds(7));
        m.RecordMerge(System.TimeSpan.FromMilliseconds(11), segmentsMerged: 3);
        m.RecordMerge(System.TimeSpan.FromMilliseconds(13), segmentsMerged: 2);
        m.RecordCommit(System.TimeSpan.FromMilliseconds(17));
        snap = m.GetSnapshot();
        Assert.Equal((1L, 7L), (snap.FlushCount, snap.FlushTotalMs));
        Assert.Equal((2L, 5L, 24L), (snap.MergeCount, snap.MergeSegments, snap.MergeTotalMs));
        Assert.Equal((1L, 17L), (snap.CommitCount, snap.CommitTotalMs));
    }

    [Fact]
    public void MeterMetricsCollector_CreatesInstruments()
    {
        using var meters = new SingleMeterFactory();
        var published = new Dictionary<string, double>();
        using var listener = new System.Diagnostics.Metrics.MeterListener
        {
            InstrumentPublished = (instrument, self) =>
            {
                if (ReferenceEquals(instrument.Meter, meters.Meter))
                    self.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            published[instrument.Name] = published.GetValueOrDefault(instrument.Name) + value);
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            published[instrument.Name] = published.GetValueOrDefault(instrument.Name) + value);
        listener.Start();

        var m = new MeterMetricsCollector(meters);
        m.RecordSearchLatency(System.TimeSpan.FromMilliseconds(7));
        m.RecordSearchLatency(System.TimeSpan.FromMilliseconds(3));
        m.RecordCacheHit();
        m.RecordCacheMiss();
        m.RecordFlush(System.TimeSpan.FromMilliseconds(1));
        m.RecordMerge(System.TimeSpan.FromMilliseconds(2), 2);
        m.RecordCommit(System.TimeSpan.FromMilliseconds(3));
        var snap = m.GetSnapshot();
        Assert.True(snap.SearchCount == 2,
            $"MeterMetricsCollector: SearchCount expected 2, got {snap.SearchCount}");
        Assert.True(snap.CacheHits == 1,
            $"MeterMetricsCollector: CacheHits expected 1, got {snap.CacheHits}");
        Assert.Equal((10d, 2d), (published["leancorpus.search.duration"], published["leancorpus.search.count"]));
        Assert.Equal(1d, published["leancorpus.cache.hits"]);
        m.Dispose();
    }

    private sealed class SingleMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        internal System.Diagnostics.Metrics.Meter Meter { get; } = new("aot-smoke-metrics");

        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) => Meter;

        public void Dispose() => Meter.Dispose();
    }

    #endregion

    #region Source generator smoke

    [Fact]
    public void SourceGen_CreateSchema()
    {
        var schema = SmokeModelIndex.CreateSchema(strict: true);
        Assert.True(schema.StrictMode);
        Assert.Equal(["count:Int64:True", "id:String:True", "title:Text:False"],
            schema.Mappings.Values.Select(static field => $"{field.Name}:{field.FieldType}:{field.IsRequired}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void SourceGen_ToDocument()
    {
        var model = new SmokeModel { Id = "sg-1", Title = "Source Gen Test", Count = 42 };
        var doc = SmokeModelIndex.ToDocument(model);
        Assert.Equal("sg-1", Assert.IsType<StringField>(doc.GetField("id")).Value);
        Assert.Equal("Source Gen Test", Assert.IsType<TextField>(doc.GetField("title")).Value);
        Assert.Equal(42, Assert.IsType<Int64Field>(doc.GetField("count")).Value);
    }

    [Fact]
    public void SourceGen_FromStoredDocument()
    {
        var storedFields = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { "sg-2" },
            ["title"] = new[] { "Stored Test" },
            ["count"] = new[] { "99" },
        };
        var stored = StoredDocument.Create(storedFields, null);
        var revived = SmokeModelIndex.FromStoredDocument(stored);
        Assert.True(revived.Id == "sg-2",
            $"SourceGen: FromStoredDocument Id expected 'sg-2', got '{revived.Id}'");
        Assert.True(revived.Title == "Stored Test",
            "SourceGen: FromStoredDocument Title mismatch");
        Assert.True(revived.Count == 99,
            $"SourceGen: FromStoredDocument Count expected 99, got {revived.Count}");
    }

    [Fact]
    public void SourceGen_MapSingleton()
    {
        var map = SmokeModelIndex.Map;
        Assert.Equal("SmokeModel", map.DocumentName);
        Assert.Same(map, SmokeModelIndex.Map);
    }

    [Fact]
    public void SourceGen_FieldsStaticClass()
    {
        Assert.True(SmokeModelIndex.Fields.Id.Name == "id",
            "SourceGen: Fields.Id.Name mismatch");
        Assert.True(SmokeModelIndex.Fields.Title.Name == "title",
            "SourceGen: Fields.Title.Name mismatch");
        Assert.True(SmokeModelIndex.Fields.Count.Name == "count",
            "SourceGen: Fields.Count.Name mismatch");
        Assert.Equal(
            [("id", FieldType.String, true, true, true), ("title", FieldType.Text, true, true, false), ("count", FieldType.Int64, true, true, true)],
            new IFieldDescriptor[] { SmokeModelIndex.Fields.Id, SmokeModelIndex.Fields.Title, SmokeModelIndex.Fields.Count }
                .Select(static field => (field.Name, field.FieldType, field.IsStored, field.IsIndexed, field.IsRequired)));
    }

    private static string[] Values(LeanDocument document)
        => [.. document.Fields.Select(static field => field.Name + "=" + field switch
        {
            StringField value => value.Value,
            TextField value => value.Value,
            Rowles.LeanCorpus.Document.Fields.Int64Field value => value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            NumericField value => value.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            _ => field.GetType().Name,
        })];

    #endregion
}
