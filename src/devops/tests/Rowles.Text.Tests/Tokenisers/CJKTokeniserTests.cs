using System.Buffers.Binary;
using System.Text;

using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;

using Xunit;

namespace Rowles.Text.Tests;

/// <summary>
/// Behavioural tests for Chinese, Japanese, Korean and ideograph tokenisation.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Tokenisers)]
public sealed class CJKTokeniserTests
{
    #region CJKBigramTokeniser fixes

    [Fact(DisplayName = "CJKBigramTokeniser: Hangul not bigrammed")]
    public void CJKBigramTokeniser_Hangul_NotBigrammed()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\uD55C\uAD6D\uC5B4", sink); // 한국어
        Assert.Single(sink.Tokens);
        Assert.Equal("\uD55C\uAD6D\uC5B4", sink.Tokens[0].Text);
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Katakana not bigrammed")]
    public void CJKBigramTokeniser_Katakana_NotBigrammed()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u30C6\u30B9\u30C8", sink); // テスト
        Assert.Single(sink.Tokens);
        Assert.Equal("\u30C6\u30B9\u30C8", sink.Tokens[0].Text);
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Hiragana not bigrammed")]
    public void CJKBigramTokeniser_Hiragana_NotBigrammed()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u3072\u3089\u304C\u306A", sink); // ひらがな
        Assert.Single(sink.Tokens);
        Assert.Equal("\u3072\u3089\u304C\u306A", sink.Tokens[0].Text);
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Mixed kanji + hiragana split correctly")]
    public void CJKBigramTokeniser_MixedScript_KanjiBigrammed_KanaWord()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u98DF\u3079\u308B", sink); // 食べる (kanji 食 + hiragana べる)
        Assert.Equal(2, sink.Tokens.Count);
        Assert.Equal("\u98DF", sink.Tokens[0].Text);  // 食 (single CJK unigram)
        Assert.Equal("\u3079\u308B", sink.Tokens[1].Text); // べる (kana word)

        sink.Tokens.Clear();
        tokeniser.Tokenise("日本語べる", sink);
        Assert.Equal(["日本", "本語", "べる"], sink.Tokens.Select(static token => token.Text));
    }

    [Theory]
    [InlineData("東京は日本の首都です", "東京 は 日本 の 首都 です")]
    [InlineData("2024年北京", "2024 年北 北京")]
    [InlineData("iPhone手机很好", "iPhone 手机 机很 很好")]
    [InlineData("대한민국大韓民國", "대한민국 大韓 韓民 民國")]
    [InlineData("서울 漢字를 한자漢로", "서울 漢字 를 한자 漢 로")]
    [InlineData("York\U00020000\U00020001 Leeds", "York \U00020000\U00020001 Leeds")]
    public void CJKBigramTokeniser_IdeographsAfterAWord_AreBigrammed(string input, string expected)
    {
        var sink = new MaterialisingTokenSink();
        new CJKBigramTokeniser().Tokenise(input, sink);

        Assert.Equal(expected.Split(' '), sink.Tokens.Select(static token => token.Text));
        Assert.All(sink.Tokens, token => Assert.Equal(token.Text, input[token.StartOffset..token.EndOffset]));
        Assert.All(sink.Tokens, static token =>
            Assert.Equal(CjkUnicode.IsIdeograph(char.ConvertToUtf32(token.Text, 0)), token.Type == CJKBigramTokeniser.CjkType));
    }

    [Fact]
    public void CJKBigramTokeniser_MixedText_GivesTheTokensOfItsPartsInOrder()
    {
        // Parts alternate between ideographs and other text, so a word must never run into the next part.
        string[] ideographs = ["日", "日本", "大韓民國", "\U00020000", "北\U00020001京"];
        string[] others = ["London", "42", "한국어", "は", "テスト", " ", ", ", "e\u0301", "Leeds 7 ", "\U00010400"];
        var random = new Random(20261230); // NOSONAR: S2245, repeatable test data.
        for (int round = 0; round < 500; round++)
        {
            var parts = Enumerable.Range(0, random.Next(2, 9))
                .Select(i => i % 2 == 0 ? others[random.Next(others.Length)] : ideographs[random.Next(ideographs.Length)]).ToArray();
            var expected = parts.SelectMany(static part => Tokens(part));

            Assert.Equal(expected, Tokens(string.Concat(parts)));
        }

        static string[] Tokens(string text)
        {
            var sink = new MaterialisingTokenSink();
            new CJKBigramTokeniser().Tokenise(text, sink);
            return sink.Tokens.Select(static token => token.Text).ToArray();
        }
    }

    [Fact(DisplayName = "CJKBigramTokeniser: CJK compatibility ideographs bigrammed")]
    public void CJKBigramTokeniser_CjkCompatibilityIdeographs_Bigrammed()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\uFA0E\uFA0F\uFA11", sink);
        Assert.Equal(["\uFA0E\uFA0F", "\uFA0F\uFA11"], sink.Tokens.Select(static token => token.Text));
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Extension B surrogate pairs not dropped")]
    public void CJKBigramTokeniser_SurrogatePair_CjkExtensionB_NotDropped()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        // U+20000 and U+20001 are CJK Extension B (supplementary plane, surrogate pairs in UTF-16)
        var input = "\U00020000\U00020001";
        tokeniser.Tokenise(input, sink);
        Assert.True(sink.Tokens.Count >= 1, $"CJK Extension B characters must not be silently dropped; got {sink.Tokens.Count} tokens");
        // The combined text of all tokens should cover both characters
        var combined = string.Concat(sink.Tokens.Select(t => t.Text));
        Assert.Equal(input, combined);
    }

    [Theory(DisplayName = "CJKBigramTokeniser: All supplementary ideograph blocks are retained")]
    [InlineData("\U0002A700\U0002A701")]
    [InlineData("\U0002B740\U0002B741")]
    [InlineData("\U0002B820\U0002B821")]
    [InlineData("\U0002CEB0\U0002CEB1")]
    [InlineData("\U00030000\U00030001")]
    [InlineData("\U00031350\U00031351")]
    public void CJKBigramTokeniser_SupplementaryIdeographBlocks_NotDropped(string input)
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();

        tokeniser.Tokenise(input, sink);

        Assert.Single(sink.Tokens);
        Assert.Equal(input, sink.Tokens[0].Text);
        Assert.Equal(CJKBigramTokeniser.CjkType, sink.Tokens[0].Type);
    }

    [Fact(DisplayName = "CJKBigramTokeniser: CJK tokens get 'cjk' type classification")]
    public void CJKBigramTokeniser_CjkRun_EmitsTypeClassification()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u4E2D\u6587", sink); // 中文
        Assert.NotEmpty(sink.Tokens);
        Assert.All(sink.Tokens, t => Assert.Equal("cjk", t.Type));
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Non-CJK word keeps existing type classification")]
    public void CJKBigramTokeniser_NonCjkWord_KeepsExistingType()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("hello", sink);
        Assert.Single(sink.Tokens);
        Assert.Equal(Token.DefaultType, sink.Tokens[0].Type); // "term"
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Supplementary Non-CJK Letters And Digits Use UTF-16 Offsets")]
    public void CJKBigramTokeniser_SupplementaryNonCjkLettersAndDigits_UseUtf16Offsets()
    {
        const string input = "A\U00010400B \U0001D7D8";
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();

        tokeniser.Tokenise(input, sink);

        Assert.Equal(["A\U00010400B", "\U0001D7D8"], sink.Tokens.Select(static token => token.Text));
        Assert.Equal([(0, 4), (5, 7)], sink.Tokens.Select(static token => (token.StartOffset, token.EndOffset)));
        Assert.Equal([Token.DefaultType, "number"], sink.Tokens.Select(static token => token.Type));
        Assert.All(sink.Tokens, static token => Assert.Equal(1, token.PositionIncrement));
        Assert.All(sink.Tokens, static token => Assert.Equal(1, token.PositionLength));
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: Supplementary Non-CJK Letters And Digits Use UTF-16 Offsets")]
    public void ChineseLexiconTokeniser_SupplementaryNonCjkLettersAndDigits_UseUtf16Offsets()
    {
        const string input = "A\U00010400B \U0001D7D8";
        var tokeniser = new ChineseLexiconTokeniser(["中文"]);
        var sink = new MaterialisingTokenSink();

        tokeniser.Tokenise(input, sink);

        Assert.Equal(["A\U00010400B", "\U0001D7D8"], sink.Tokens.Select(static token => token.Text));
        Assert.Equal([(0, 4), (5, 7)], sink.Tokens.Select(static token => (token.StartOffset, token.EndOffset)));
        Assert.Equal([Token.DefaultType, "number"], sink.Tokens.Select(static token => token.Type));
        Assert.All(sink.Tokens, static token => Assert.Equal(1, token.PositionIncrement));
        Assert.All(sink.Tokens, static token => Assert.Equal(1, token.PositionLength));
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Punctuation only produces no tokens")]
    public void CJKBigramTokeniser_PunctuationOnly_NoTokens()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("!@#$%", sink);
        Assert.Empty(sink.Tokens);
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Empty string produces no tokens")]
    public void CJKBigramTokeniser_EmptyString_NoTokens()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("", sink);
        Assert.Empty(sink.Tokens);
    }

    [Fact(DisplayName = "CJKBigramTokeniser: ASCII-only standard tokenisation unaffected")]
    public void CJKBigramTokeniser_AsciiOnly_StandardTokenisation()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("hello world", sink);
        Assert.Equal(2, sink.Tokens.Count);
        Assert.Equal("hello", sink.Tokens[0].Text);
        Assert.Equal("world", sink.Tokens[1].Text);
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Two CJK chars produce one bigram")]
    public void CJKBigramTokeniser_TwoChars_OneBigram()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u4E2D\u6587", sink); // 中文
        Assert.Single(sink.Tokens);
        Assert.Equal("\u4E2D\u6587", sink.Tokens[0].Text);
    }

    [Fact(DisplayName = "CJKBigramTokeniser: Three CJK chars produce two overlapping bigrams")]
    public void CJKBigramTokeniser_ThreeChars_TwoBigrams()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u4E2D\u6587\u6D4B", sink); // 中文测
        Assert.Equal(2, sink.Tokens.Count);
        Assert.Equal("\u4E2D\u6587", sink.Tokens[0].Text); // 中文
        Assert.Equal("\u6587\u6D4B", sink.Tokens[1].Text); // 文测
    }

    #endregion

    #region Stop word behaviour

    [Fact(DisplayName = "CJKBigramTokeniser: Chinese stop word not filtered by bigram output")]
    public void CJKBigramTokeniser_ChineseStopWord_NotFilteredByBigram()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new MaterialisingTokenSink();
        // 我的猫: 的 is a Chinese stop word but appears in bigrams 我的 and 的猫
        tokeniser.Tokenise("\u6211\u7684\u732B", sink); // 我的猫
        // With CJKBigramTokeniser, the 3 chars produce 2 bigrams: 我的, 的猫
        Assert.Equal([("\u6211\u7684", 0, 2), ("\u7684\u732B", 1, 3)], sink.Tokens.Select(static token => (token.Text, token.StartOffset, token.EndOffset)));
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: OOV stop word is emitted before filtering")]
    public void ChineseLexiconTokeniser_OovStopWord_EmittedBeforeFiltering()
    {
        // The tokeniser emits OOV CJK characters as unigrams. Stop word
        // filtering happens at the LanguageAnalyser level, not the tokeniser.
        var lexicon = new List<string> { "\u6211", "\u732B" }; // 我, 猫
        var tokeniser = new ChineseLexiconTokeniser(lexicon);
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u6211\u7684\u732B", sink); // 我的猫 (的 excluded from lexicon)

        Assert.Equal(3, sink.Tokens.Count);
        Assert.Equal("\u6211", sink.Tokens[0].Text); // 我 (lexicon match)
        Assert.Equal("\u7684", sink.Tokens[1].Text); // 的 (OOV unigram)
        Assert.Equal("\u732B", sink.Tokens[2].Text); // 猫 (lexicon match)
    }

    #endregion

    #region ChineseLexiconTokeniser

    [Fact(DisplayName = "ChineseLexiconTokeniser: Longest match preferred over subwords")]
    public void ChineseLexiconTokeniser_LongestMatch_Preferred()
    {
        var lexicon = new List<string> { "\u4E2D\u56FD", "\u4E2D", "\u56FD" }; // 中国, 中, 国
        var tokeniser = new ChineseLexiconTokeniser(lexicon);
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u4E2D\u56FD", sink); // 中国
        Assert.Single(sink.Tokens);
        Assert.Equal("\u4E2D\u56FD", sink.Tokens[0].Text); // 中国 (max match)
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: Longest prefix and unknown fallback preserve token contract")]
    public void ChineseLexiconTokeniser_LongestPrefixAndFallback_PreservesTokenContract()
    {
        var tokeniser = new ChineseLexiconTokeniser(["\u4E2D", "\u4E2D\u56FD", "\u4E2D\u56FD\u4EBA"]);
        var sink = new MaterialisingTokenSink();
        const string input = "\u4E2D\u56FD\u4EBA\u6587"; // 中国人文

        tokeniser.Tokenise(input, sink);

        Assert.Equal(
            new[]
            {
                ("\u4E2D\u56FD\u4EBA", 0, 3, ChineseLexiconTokeniser.CjkType, 1, 1),
                ("\u6587", 3, 4, ChineseLexiconTokeniser.CjkType, 1, 1)
            },
            sink.Tokens.Select(static token =>
                (token.Text, token.StartOffset, token.EndOffset, token.Type, token.PositionIncrement, token.PositionLength)));
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: Unknown characters fall back to unigram")]
    public void ChineseLexiconTokeniser_UnknownCharacters_FallbackUnigram()
    {
        var lexicon = new List<string> { "\u4E2D" }; // 中 only
        var tokeniser = new ChineseLexiconTokeniser(lexicon);
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u4E2D\u6587", sink); // 中文 (文 is OOV)
        Assert.Equal(2, sink.Tokens.Count);
        Assert.Equal("\u4E2D", sink.Tokens[0].Text); // 中
        Assert.Equal("\u6587", sink.Tokens[1].Text);  // 文 (fallback unigram)
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: All unknown characters emitted as unigrams")]
    public void ChineseLexiconTokeniser_AllUnknown_Unigrams()
    {
        var lexicon = new List<string> { "\u732B" }; // 猫 only
        var tokeniser = new ChineseLexiconTokeniser(lexicon);
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u4F60\u597D", sink); // 你好 (neither in lexicon)
        Assert.Equal(2, sink.Tokens.Count);
        Assert.Equal("\u4F60", sink.Tokens[0].Text); // 你
        Assert.Equal("\u597D", sink.Tokens[1].Text); // 好
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: Mixed CJK and ASCII preserved")]
    public void ChineseLexiconTokeniser_MixedCjkAndAscii()
    {
        var lexicon = new List<string> { "\u4F60\u597D" }; // 你好
        var tokeniser = new ChineseLexiconTokeniser(lexicon);
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("hello\u4F60\u597Dworld", sink); // hello你好world
        Assert.Equal(3, sink.Tokens.Count);
        Assert.Equal("hello", sink.Tokens[0].Text);
        Assert.Equal("\u4F60\u597D", sink.Tokens[1].Text); // 你好
        Assert.Equal("world", sink.Tokens[2].Text);
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: Empty string produces no tokens")]
    public void ChineseLexiconTokeniser_EmptyString_NoTokens()
    {
        var tokeniser = new ChineseLexiconTokeniser(new[] { "\u4E2D" });
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("", sink);
        Assert.Empty(sink.Tokens);
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: Null lexicon throws ArgumentNullException")]
    public void ChineseLexiconTokeniser_NullLexicon_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ChineseLexiconTokeniser(null!));
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: Empty lexicon throws ArgumentException")]
    public void ChineseLexiconTokeniser_EmptyLexicon_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new ChineseLexiconTokeniser(Array.Empty<string>()));
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: FromStream loads lexicon correctly")]
    public void ChineseLexiconTokeniser_FromStream_LoadsCorrectly()
    {
        var lexiconText = "\u4E2D\u56FD\n\u4E2D\u6587\n"; // 中国, 中文
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(lexiconText));
        var tokeniser = ChineseLexiconTokeniser.FromStream(stream);
        var sink = new MaterialisingTokenSink();
        // Both words of the list, and one that is not in it.
        tokeniser.Tokenise("\u4E2D\u56FD\u4E2D\u6587\u4EBA\u6C11", sink); // 中国中文人民
        Assert.Equal(["\u4E2D\u56FD", "\u4E2D\u6587", "\u4EBA", "\u6C11"], sink.Tokens.Select(static token => token.Text));
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: CJK tokens get 'cjk' type")]
    public void ChineseLexiconTokeniser_TypeClassification_CjkType()
    {
        var lexicon = new List<string> { "\u4E2D" };
        var tokeniser = new ChineseLexiconTokeniser(lexicon);
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u4E2D", sink); // 中
        Assert.Single(sink.Tokens);
        Assert.Equal("cjk", sink.Tokens[0].Type);
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: Supplementary ideographs remain complete")]
    public void ChineseLexiconTokeniser_SupplementaryIdeographs_FallbackByCodePoint()
    {
        var tokeniser = new ChineseLexiconTokeniser(new[] { "\u4E2D" });
        var sink = new MaterialisingTokenSink();
        var input = "\U00020000\U00020001";

        tokeniser.Tokenise(input, sink);

        Assert.Equal(2, sink.Tokens.Count);
        Assert.Equal("\U00020000", sink.Tokens[0].Text);
        Assert.Equal("\U00020001", sink.Tokens[1].Text);
        Assert.Equal((0, 2), (sink.Tokens[0].StartOffset, sink.Tokens[0].EndOffset));
        Assert.Equal((2, 4), (sink.Tokens[1].StartOffset, sink.Tokens[1].EndOffset));
    }

    [Fact(DisplayName = "ChineseLexiconTokeniser: Stop words applied correctly")]
    public void ChineseLexiconTokeniser_StopWords_Applied()
    {
        var analyser = new LanguageAnalyser(
            new ChineseLexiconTokeniser(new[] { "\u6211", "\u732B" }), // 我, 猫
            StopWords.Chinese,
            stemmer: null);
        var sink = new MaterialisingTokenSink();
        analyser.Analyse("\u6211\u7684\u732B", sink); // 我的猫
        // Both 我 and 的 are stop words.
        Assert.Equal("\u732B", Assert.Single(sink.Tokens).Text);
    }
    #endregion

    #region Japanese tokeniser

    [Fact(DisplayName = "JapaneseDictionary: Is the explicit disposable resource owner")]
    public void JapaneseDictionary_ExplicitlyOwnsCustomResource()
    {
        Assert.True(typeof(JapaneseDictionary).IsPublic);
        Assert.True(typeof(IDisposable).IsAssignableFrom(typeof(JapaneseDictionary)));
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(JapaneseTokeniser)));
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(Analyser)));
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(LanguageAnalyser)));
    }

    [Fact(DisplayName = "JapaneseDictionary: Disposal closes the owner and invalidates borrowers")]
    public void JapaneseDictionary_Dispose_ClosesCustomResource()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"japanese_owner_{Guid.NewGuid():N}.jlc");
        File.Copy(JapaneseTokeniser.DefaultDictionaryPath, path);

        try
        {
            using var dictionary = new JapaneseDictionary(path);
            var tokeniser = new JapaneseTokeniser(dictionary);
            var sink = new MaterialisingTokenSink();
            const string input = "\u79C1\u306F\u5B66\u751F\u3067\u3059";

            tokeniser.Tokenise(input, sink);

            Assert.Equal(
                new[]
                {
                    ("\u79C1", 0, 1, 1, 1, JapaneseTokeniser.JapaneseType),
                    ("\u306F", 1, 2, 1, 1, JapaneseTokeniser.JapaneseType),
                    ("\u5B66\u751F", 2, 4, 1, 1, JapaneseTokeniser.JapaneseType),
                    ("\u3067\u3059", 4, 6, 1, 1, JapaneseTokeniser.JapaneseType)
                },
                sink.Tokens.Select(static token =>
                    (token.Text, token.StartOffset, token.EndOffset, token.PositionIncrement, token.PositionLength, token.Type)));

            string Mappings() => OperatingSystem.IsLinux() ? File.ReadAllText("/proc/self/maps") : "";
            if (OperatingSystem.IsLinux())
                Assert.Contains(Path.GetFileName(path), Mappings(), StringComparison.Ordinal);

            dictionary.Dispose();
            // Elsewhere, deleting the file below fails while it is mapped.
            Assert.DoesNotContain(Path.GetFileName(path), Mappings(), StringComparison.Ordinal);
            Assert.Throws<ObjectDisposedException>(() => tokeniser.Tokenise("\u79C1", new MaterialisingTokenSink()));
            dictionary.Dispose();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(DisplayName = "JapaneseTokeniser: Thread-local instances share the process dictionary")]
    public void JapaneseTokeniser_ThreadLocalDefault_SharesProcessDictionary()
    {
        var original = new JapaneseTokeniser();
        var clone = Assert.IsType<JapaneseTokeniser>(original.CreateThreadLocalTokeniser());

        Assert.Same(original.Dictionary, clone.Dictionary);
    }

    [Fact(DisplayName = "LanguageAnalyser: Caller retains custom dictionary ownership")]
    public void LanguageAnalyser_CustomDictionary_RemainsCallerOwned()
    {
        using var dictionary = new JapaneseDictionary(JapaneseTokeniser.DefaultDictionaryPath);
        var analyser = new LanguageAnalyser(
            new JapaneseTokeniser(dictionary),
            StopWords.Japanese,
            stemmer: null);
        IAnalyser worker = analyser.CreateThreadLocalAnalyser();
        var sink = new MaterialisingTokenSink();

        worker.Analyse("\u79C1\u306F\u5B66\u751F\u3067\u3059", sink);

        Assert.Equal(new[] { "\u5B66\u751F" }, sink.Tokens.Select(static token => token.Text));
        dictionary.Dispose();
        Assert.Throws<ObjectDisposedException>(() => analyser.Analyse("\u79C1", new MaterialisingTokenSink()));
        Assert.Throws<ObjectDisposedException>(() => worker.Analyse("\u79C1", new MaterialisingTokenSink()));
    }

    [Fact(DisplayName = "AnalyserFactory: Owned Japanese analyser disposes its custom dictionary")]
    public void AnalyserFactory_CreateOwnedJapaneseAnalyser_OwnsDictionary()
    {
        using var analyser = AnalyserFactory.CreateOwnedJapaneseAnalyser(JapaneseTokeniser.DefaultDictionaryPath);
        IAnalyser worker = analyser.CreateThreadLocalAnalyser();
        var sink = new MaterialisingTokenSink();

        worker.Analyse("\u79C1\u306F\u5B66\u751F\u3067\u3059", sink);

        Assert.Equal(new[] { "\u5B66\u751F" }, sink.Tokens.Select(static token => token.Text));
        analyser.Dispose();
        Assert.Throws<ObjectDisposedException>(() => analyser.Analyse("\u79C1", new MaterialisingTokenSink()));
        Assert.Throws<ObjectDisposedException>(() => worker.Analyse("\u79C1", new MaterialisingTokenSink()));
    }

    [Fact(DisplayName = "JapaneseDictionary: Disposal waits for active tokenisation")]
    public async Task JapaneseDictionary_Dispose_WaitsForActiveTokenisation()
    {
        using var dictionary = new JapaneseDictionary(JapaneseTokeniser.DefaultDictionaryPath);
        var tokeniser = new JapaneseTokeniser(dictionary);
        var enteredSink = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSink = new ManualResetEventSlim();
        var disposeThread = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new BlockingTokenSink(enteredSink, releaseSink);
        // The sink blocks its thread, so both operations get dedicated threads: on a loaded thread pool
        // a queued Dispose could otherwise wait past the sink's release timeout.
        Task tokenise = Task.Factory.StartNew(
            () => tokeniser.Tokenise("\u79C1", sink),
            TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task dispose = Task.CompletedTask;

        try
        {
            await enteredSink.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            dispose = Task.Factory.StartNew(() =>
            {
                disposeThread.TrySetResult(Thread.CurrentThread);
                dictionary.Dispose();
            }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Thread disposing = await disposeThread.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            // The disposing thread is seen blocked, not merely slow to start.
            Assert.True(SpinWait.SpinUntil(() => dispose.IsCompleted || disposing.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(4)));
            Assert.False(dispose.IsCompleted, "Disposal must wait for the active tokenisation call.");
        }
        finally
        {
            releaseSink.Set();
        }

        await Task.WhenAll(tokenise, dispose).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Throws<ObjectDisposedException>(() => tokeniser.Tokenise("\u79C1", new MaterialisingTokenSink()));
    }

    [Fact(DisplayName = "JapaneseTokeniser: Simple sentence segments")]
    public void JapaneseTokeniser_SimpleSentence_Segments()
    {
        var tokeniser = new JapaneseTokeniser();
        var sink = new MaterialisingTokenSink();
        var input = "\u79C1\u306F\u5B66\u751F\u3067\u3059"; // 私は学生です

        tokeniser.Tokenise(input, sink);

        Assert.Equal(new[] { "\u79C1", "\u306F", "\u5B66\u751F", "\u3067\u3059" },
            sink.Tokens.Select(static token => token.Text));
        Assert.Equal(new[] { (0, 1), (1, 2), (2, 4), (4, 6) },
            sink.Tokens.Select(static token => (token.StartOffset, token.EndOffset)));
        Assert.All(sink.Tokens, static token => Assert.Equal(JapaneseTokeniser.JapaneseType, token.Type));
    }

    [Fact(DisplayName = "JapaneseTokeniser: Known word produces output")]
    public void JapaneseTokeniser_KnownWord_ProducesSingleToken()
    {
        var tokeniser = new JapaneseTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("\u98DF\u3079\u308B", sink); // 食べる
        Assert.Equal(new[] { "\u98DF\u3079\u308B" }, sink.Tokens.Select(static token => token.Text));
    }

    [Fact(DisplayName = "JapaneseTokeniser: Empty string produces no tokens")]
    public void JapaneseTokeniser_EmptyString_NoTokens()
    {
        var tokeniser = new JapaneseTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("", sink);
        Assert.Empty(sink.Tokens);
    }

    [Fact(DisplayName = "JapaneseTokeniser: ASCII path unaffected")]
    public void JapaneseTokeniser_AsciiOnly_StandardTokenisation()
    {
        var tokeniser = new JapaneseTokeniser();
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise("hello, world! (v2)", sink);
        Assert.Equal([("hello", 0, 5), ("world", 7, 12), ("v", 15, 16), ("2", 16, 17)], sink.Tokens.Select(static token => (token.Text, token.StartOffset, token.EndOffset)));
    }

    [Fact(DisplayName = "JapaneseTokeniser: Missing dictionary throws FileNotFoundException")]
    public void JapaneseTokeniser_MissingDictionary_ThrowsFileNotFoundException()
    {
        var nonExistentPath = RepositoryTemporaryStorage.NewPath("tests", "kuromoji_nonexistent_");
        Assert.Throws<FileNotFoundException>(() => new JapaneseDictionary(nonExistentPath));
    }

    [Fact(DisplayName = "JapaneseTokeniser: Corrupt codec section is rejected")]
    public void JapaneseTokeniser_CorruptCodec_ThrowsInvalidDataException()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"japanese_corrupt_{Guid.NewGuid():N}.jlc");
        try
        {
            File.Copy(JapaneseTokeniser.DefaultDictionaryPath, path);
            int sections;
            byte[] table;
            using (var whole = File.OpenRead(path))
            {
                var header = new byte[12];
                whole.ReadExactly(header);
                sections = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
                Assert.InRange(sections, 2, 32);
                table = new byte[sections * 32];
                whole.ReadExactly(table);
            }

            // One wrong byte in the middle of any section.
            for (int section = 0; section < sections; section++)
            {
                var entry = table.AsSpan(section * 32);
                long middle = BinaryPrimitives.ReadInt64LittleEndian(entry[8..]) + (BinaryPrimitives.ReadInt64LittleEndian(entry[16..]) / 2);
                Flip(middle);
                Assert.Throws<InvalidDataException>(() => new JapaneseDictionary(path));
                Flip(middle);
            }

            new JapaneseDictionary(path).Dispose();

            // Nothing else may have the file open: a dictionary that was refused has let go of it.
            void Flip(long offset)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                stream.Position = offset;
                int value = stream.ReadByte();
                stream.Position = offset;
                stream.WriteByte((byte)(value ^ 0xFF));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(DisplayName = "JapaneseTokeniser: Truncated codec is rejected")]
    public void JapaneseTokeniser_TruncatedCodec_ThrowsInvalidDataException()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"japanese_truncated_{Guid.NewGuid():N}.jlc");
        try
        {
            File.WriteAllBytes(path, "JLC1"u8.ToArray());
            Assert.Throws<InvalidDataException>(() => new JapaneseDictionary(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(DisplayName = "JapaneseTokeniser: Warm tokenisation does not allocate")]
    public async Task JapaneseTokeniser_WarmPath_ZeroAllocation()
    {
        var tokeniser = new JapaneseTokeniser();
        var sink = new CountingTokenSink();
        const string Input = "\u79C1\u306F\u5B66\u751F\u3067\u3059";

        // Warm and measure the same loop on one dedicated thread. The lattice
        // scratch space is thread-local and the runner owns its worker threads.
        long allocated = await Task.Factory.StartNew(() =>
        {
            RunBatch();
            return AllocationMeter.Lowest(RunBatch);
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Assert.Equal(400, sink.Count);
        Assert.Equal(0, allocated);

        void RunBatch()
        {
            sink.Reset();
            for (int i = 0; i < 100; i++)
                tokeniser.Tokenise(Input, sink);
        }
    }

    [Fact(DisplayName = "JapaneseTokeniser: Concurrent calls remain independent")]
    public void JapaneseTokeniser_ConcurrentCalls_AreIndependent()
    {
        var tokeniser = new JapaneseTokeniser();
        // Different texts of different lengths, so that work shared between threads would show.
        string[] parts = ["\u79C1\u306F\u5B66\u751F\u3067\u3059", "\u6771\u4EAC\u90FD\u306B\u4F4F\u3080", "\u3053\u308C\u306F\u30C6\u30B9\u30C8", "hello \u65E5\u672C\u8A9E"];
        string[] texts = [.. Enumerable.Range(0, 64).Select(i => string.Concat(Enumerable.Range(0, 1 + (i % 9)).Select(j => parts[(i + j) % parts.Length])))];
        string[] expected = [.. texts.Select(Tokenise)];
        Assert.Equal("\u79C1 \u306F \u5B66\u751F \u3067\u3059", expected[0]);

        Parallel.For(0, 40 * texts.Length, i => Assert.Equal(expected[i % texts.Length], Tokenise(texts[i % texts.Length])));

        string Tokenise(string text)
        {
            var sink = new MaterialisingTokenSink();
            tokeniser.Tokenise(text, sink);
            return string.Join(' ', sink.Tokens.Select(static token => token.Text));
        }
    }

    #endregion

    #region AnalyserFactory wiring

    [Fact(DisplayName = "AnalyserFactory: Chinese has stop words configured")]
    public void AnalyserFactory_Chinese_HasStopWords()
    {
        var analyser = AnalyserFactory.Create("zh");
        var sink = new MaterialisingTokenSink();
        analyser.Analyse("\u7684", sink); // 的 alone (Chinese stop word)
        Assert.Empty(sink.Tokens);
    }

    #endregion

    private sealed class CountingTokenSink : ISpanTokenSink
    {
        internal int Count { get; private set; }

        public void Add(
            ReadOnlySpan<char> text,
            int startOffset,
            int endOffset,
            string type = Token.DefaultType,
            int positionIncrement = 1,
            byte[]? payload = null)
        {
            Count++;
        }

        internal void Reset() => Count = 0;
    }

    private sealed class BlockingTokenSink(TaskCompletionSource entered, ManualResetEventSlim release) : ISpanTokenSink
    {
        public void Add(
            ReadOnlySpan<char> text,
            int startOffset,
            int endOffset,
            string type = Token.DefaultType,
            int positionIncrement = 1,
            byte[]? payload = null)
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The test did not release the Japanese token sink.");
        }
    }

    [Theory(DisplayName = "AnalyserFactory: Chinese, Japanese and Korean use their own tokenisers")]
    [InlineData("zh", "\u6211\u7684\u732B\u5728\u4E2D\u534E\u4EBA\u6C11\u5171\u548C\u56FD, \u5317\u4EAC\u5927\u5B66 test", "\u732B")]
    [InlineData("ja", "\u79C1\u306F\u5B66\u751F\u3067\u3059\u3002\u6771\u4EAC\u90FD\u306B\u4F4F\u3080\u30C6\u30B9\u30C8", "\u5B66\u751F")]
    [InlineData("ko", "\uD55C\uAD6D\uC5B4 \uD14C\uC2A4\uD2B8 \u65E5\u672C\u8A9E test", "\uD55C\uAD6D\uC5B4")]
    public void AnalyserFactory_Cjk_UsesItsOwnTokeniser(string language, string text, string word)
    {
#pragma warning disable CS0618 // The small built-in lexicon is what the factory uses until another is registered.
        ISpanTokeniser tokeniser = language switch
        {
            "zh" => new ChineseLexiconTokeniser(ChineseLexicon.Default),
            "ja" => new JapaneseTokeniser(),
            _ => new CJKBigramTokeniser(),
        };
#pragma warning restore CS0618
        var raw = new MaterialisingTokenSink();
        tokeniser.Tokenise(text, raw);
        var analysed = new MaterialisingTokenSink();
        AnalyserFactory.Create(language).Analyse(text, analysed);

        var stopWords = StopWords.ForLanguage(language)!;
        Assert.Equal(raw.Tokens.Where(token => !stopWords.Contains(token.Text)).Select(static token => (token.Text, token.StartOffset, token.EndOffset)),
            analysed.Tokens.Select(static token => (token.Text, token.StartOffset, token.EndOffset)));
        Assert.Contains(word, analysed.Tokens.Select(static token => token.Text));
    }
}
