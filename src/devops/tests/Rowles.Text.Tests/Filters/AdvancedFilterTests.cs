using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.Text.Tests;
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public sealed class AdvancedFilterTests
{
    [Fact(DisplayName = "Keep Word Filter: Retains Only Configured Words")]
    public void KeepWordFilter_RetainsOnlyConfiguredWords()
    {
        var tokens = new List<Token> { new("search", 0, 6), new("engine", 7, 13), new("corpus", 14, 20) };
        var filter = new KeepWordFilter(["search", "corpus"]);

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Equal(["search", "corpus"], tokens.Select(static token => token.Text));
    }

    [Fact(DisplayName = "Limit Token Count Filter: Truncates Stream")]
    public void LimitTokenCountFilter_TruncatesStream()
    {
        var tokens = new List<Token> { new("a", 0, 1), new("b", 2, 3), new("c", 4, 5) };
        var filter = new LimitTokenCountFilter(2);

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Equal(["a", "b"], tokens.Select(static token => token.Text));
    }

    [Fact(DisplayName = "Type Token Filter: Keeps Matching Types")]
    public void TypeTokenFilter_KeepsMatchingTypes()
    {
        var tokens = new List<Token>
        {
            new("search", 0, 6, MediaWikiTokeniser.CategoryType),
            new("example.com", 7, 18, UrlEmailTokeniser.UrlType),
            new("engine", 19, 25, MediaWikiTokeniser.InternalLinkType)
        };
        var filter = new TypeTokenFilter([MediaWikiTokeniser.CategoryType, MediaWikiTokeniser.InternalLinkType]);

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Equal([MediaWikiTokeniser.CategoryType, MediaWikiTokeniser.InternalLinkType], tokens.Select(static token => token.Type));
    }

    [Fact(DisplayName = "Metaphone Filter: Injected Code Shares Position")]
    public void MetaphoneFilter_InjectedCode_SharesPosition()
    {
        var tokens = new List<Token> { new("phone", 0, 5) };
        var filter = new MetaphoneFilter();

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Equal(["phone", "FN"], tokens.Select(static token => token.Text));
        Assert.Equal([1, 0], tokens.Select(static token => token.PositionIncrement));
    }

    [Theory(DisplayName = "Metaphone Filter: Words Get The Code Of Their Sound")]
    [InlineData("ghost", "KST")]
    [InlineData("night", "NT")]
    [InlineData("high", "H")]
    [InlineData("daughter", "TTR")]
    [InlineData("why", "W")]
    [InlineData("who", "W")]
    [InlineData("white", "WT")]
    [InlineData("school", "SKL")]
    [InlineData("science", "SNS")]
    [InlineData("church", "XRX")]
    [InlineData("cyan", "SYN")]
    [InlineData("bridge", "BRJ")]
    [InlineData("match", "MX")]
    [InlineData("knight", "NT")]
    [InlineData("wright", "RT")]
    [InlineData("thames", "0MS")]
    [InlineData("phone", "FN")]
    [InlineData("signal", "SNL")]
    [InlineData("xavier", "SFR")]
    [InlineData("lamb", "LM")]
    [InlineData("quick", "KK")]
    [InlineData("station", "STXN")]
    [InlineData("aesop", "ESP")]
    [InlineData("windsor", "WNTSR")]
    public void MetaphoneFilter_GivesTheCodeOfTheSound(string word, string code)
    {
        var sink = new MaterialisingTokenSink();
        new MetaphoneFilter(inject: false).Apply(word, 0, word.Length, Token.DefaultType, 1, null, sink);

        Assert.Equal(code, Assert.Single(sink.Tokens).Text);
    }

    [Fact(DisplayName = "Phonetic Alternates Filter: Emits Alternates At Same Position")]
    public void PhoneticAlternatesFilter_EmitsAlternatesAtSamePosition()
    {
        var tokens = new List<Token> { new("schwarz", 0, 7) };
        var filter = new PhoneticAlternatesFilter();

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.True(tokens.Count >= 2);
        Assert.Equal("schwarz", tokens[0].Text);
        Assert.All(tokens.Skip(1), static token => Assert.Equal((0, 0, 7), (token.PositionIncrement, token.StartOffset, token.EndOffset)));
        Assert.Equal(tokens.Count, tokens.Select(static token => token.Text).Distinct().Count());
        // Another spelling of the name has a sound in common with it, and another name has none.
        Assert.NotEmpty(Sounds("schulz").Intersect(Sounds("shulz")));
        Assert.Empty(Sounds("schulz").Intersect(Sounds("miller")));

        static IEnumerable<string> Sounds(string name)
        {
            var sink = new MaterialisingTokenSink();
            new PhoneticAlternatesFilter(inject: false).Apply(name, 0, name.Length, Token.DefaultType, 1, null, sink);
            return sink.Tokens.Select(static token => token.Text);
        }
    }

    [Theory(DisplayName = "Phonetic Alternates Filter: Names Get The Codes Of Their Other Spellings")]
    [InlineData("schmidt", 4, "SKMTT XMTT")]
    [InlineData("jung", 4, "JNK YNK")]
    [InlineData("jung", 1, "JNK")]
    [InlineData("khan", 4, "KHN HN")]
    [InlineData("kowalczyk", 4, "KWLKSK KFLKSK KWLTSK KWLXK")]
    [InlineData("kowalczyk", 3, "KWLKSK KFLKSK KWLTSK")]
    [InlineData("kowalczyk", 10, "KWLKSK KFLKSK KWLTSK KWLXK KFLTSK KFLXK")]
    [InlineData("philip", 4, "FLP")]
    [InlineData("katz", 4, "KTS")]
    [InlineData("Jäger", 4, "JJR YJR")]
    [InlineData("1845", 4, "1845")]
    public void PhoneticAlternatesFilter_GivesTheCodesOfOtherSpellings(string name, int most, string codes)
    {
        var sink = new MaterialisingTokenSink();
        new PhoneticAlternatesFilter(inject: false, most).Apply(name, 0, name.Length, Token.DefaultType, 1, null, sink);

        Assert.Equal(codes.Split(' '), sink.Tokens.Select(static token => token.Text));
        Assert.Equal(1, sink.Tokens[0].PositionIncrement);
        Assert.All(sink.Tokens.Skip(1), static token => Assert.Equal(0, token.PositionIncrement));
    }

    [Fact(DisplayName = "Hunspell Dictionary: Bracketed Suffix Condition Is Honoured")]
    public void HunspellDictionary_BracketedSuffixCondition_IsHonoured()
    {
        const string aff = """
SET UTF-8
SFX Y Y 1
SFX Y y ies [^aeiou]y
""";
        const string dic = """
2
party/Y
play/Y
""";
        var dictionary = HunspellDictionary.Parse(aff, dic);

        Assert.Contains("party", dictionary.Stem("parties"));
        Assert.Empty(dictionary.Stem("plaies"));
    }

    [Fact(DisplayName = "Hunspell Dictionary: Cross Product Suffix Condition Uses Prefix Candidate")]
    public void HunspellDictionary_CrossProductSuffixCondition_UsesPrefixCandidate()
    {
        const string aff = """
SET UTF-8
PFX R Y 1
PFX R 0 re .
SFX D Y 1
SFX D 0 ing rework
""";
        const string dic = """
1
work/RD
""";

        var dictionary = HunspellDictionary.Parse(aff, dic);

        Assert.Contains("work", dictionary.Stem("reworking"));
    }

    [Fact(DisplayName = "Hunspell Dictionary: Malformed Cross Product Does Not Throw")]
    public void HunspellDictionary_MalformedCrossProduct_DoesNotThrow()
    {
        const string aff = """
SET UTF-8
PFX R Y 1
PFX R abc 0 .
SFX D Y 1
SFX D abc x .
""";
        const string dic = """
1
abc/RD
""";

        var dictionary = HunspellDictionary.Parse(aff, dic);

        Assert.Contains("abc", dictionary.Stem("abc"));
    }

    [Theory]
    [InlineData("PFX A Y 1", "Unexpected end of Hunspell AFF rules.")]
    [InlineData("PFX A Y 1\nPFX A 0 re", "Invalid Hunspell AFF rule: 'PFX A 0 re'.")]
    public void HunspellDictionary_RejectsIncompleteAffixBlocks(string affixes, string message)
    {
        var error = Assert.Throws<InvalidDataException>(() => HunspellDictionary.Parse(affixes, "1\nwork/A"));
        Assert.Equal(message, error.Message);
    }

    [Fact(DisplayName = "Hunspell Dictionary: AFF Count Rejects Wrong Directive")]
    public void HunspellDictionary_AffCountRejectsWrongDirective()
    {
        const string aff = """
SET UTF-8
PFX A Y 2
PFX A 0 re .
SFX A 0 ing .
""";
        const string dic = """
1
work/A
""";

        Assert.Throws<InvalidDataException>(() => HunspellDictionary.Parse(aff, dic));
    }

    [Fact(DisplayName = "Hunspell Dictionary: AFF Count Rejects Wrong Flag")]
    public void HunspellDictionary_AffCountRejectsWrongFlag()
    {
        const string aff = """
SET UTF-8
SFX A Y 1
SFX B 0 ing .
""";
        const string dic = """
1
work/A
""";

        Assert.Throws<InvalidDataException>(() => HunspellDictionary.Parse(aff, dic));
    }

    [Fact(DisplayName = "Hunspell Dictionary: Generated Form Limit Rejects Runaway Rules")]
    public void HunspellDictionary_GeneratedFormLimit_RejectsRunawayRules()
    {
        const string aff = """
SET UTF-8
PFX A Y 2
PFX A 0 re .
PFX A 0 pre .
SFX B Y 2
SFX B 0 ing .
SFX B 0 ed .
""";
        const string dic = """
1
play/AB
""";

        Assert.Throws<InvalidDataException>(() => HunspellDictionary.Parse(aff, dic, maxGeneratedFormsPerEntry: 2));
    }

    [Fact(DisplayName = "Flatten Graph Filter: Normalises Leading Zero Position Increment")]
    public void FlattenGraphFilter_NormalisesLeadingZeroPositionIncrement()
    {
        var tokens = new List<Token>
        {
            new("alpha", 0, 5, positionIncrement: 0),
            new("ALF", 0, 5, positionIncrement: 0),
            new("beta", 6, 10, positionIncrement: 1)
        };
        var filter = new FlattenGraphFilter();

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        filter.Finish(matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Equal([1, 0, 1], tokens.Select(static token => token.PositionIncrement));
        Assert.All(tokens, static token => Assert.Equal(1, token.PositionLength));
    }

    [Fact(DisplayName = "Hunspell Dictionary: Prefix Suffix Cross Product Generates Stem")]
    public void HunspellDictionary_PrefixSuffixCrossProduct_GeneratesStem()
    {
        const string aff = """
SET UTF-8
PFX R Y 1
PFX R 0 re .
SFX D Y 1
SFX D 0 ing .
""";
        const string dic = """
1
play/RD
""";
        var dictionary = HunspellDictionary.Parse(aff, dic);

        Assert.Contains("play", dictionary.Stem("replaying"));
    }

    [Fact(DisplayName = "Hunspell Stem Filter: Replaces Surface Form With Stem")]
    public void HunspellStemFilter_ReplacesSurfaceFormWithStem()
    {
        const string aff = """
SET UTF-8
SFX D Y 1
SFX D 0 ing .
""";
        const string dic = """
1
play/D
""";
        var filter = new HunspellStemFilter(HunspellDictionary.Parse(aff, dic));
        var tokens = new List<Token> { new("playing", 0, 7) };

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Equal("play", Assert.Single(tokens).Text);
    }

    [Fact(DisplayName = "Hunspell Dictionary: AF Alias Resolves Numeric Flag References")]
    public void HunspellDictionary_AF_Alias_ResolvesNumericFlags()
    {
        const string aff = """
SET UTF-8
AF 1 AB
PFX A Y 1
PFX A 0 re .
SFX B Y 1
SFX B 0 ing .
""";
        const string dic = """
1
play/1
""";
        var dictionary = HunspellDictionary.Parse(aff, dic);

        Assert.Contains("play", dictionary.Stem("replaying"));
    }

    [Fact(DisplayName = "Hunspell Dictionary: Character Range Condition Is Expanded")]
    public void HunspellDictionary_CharacterRangeCondition_IsExpanded()
    {
        const string aff = """
SET UTF-8
PFX A Y 1
PFX A 0 re [a-p]
""";
        const string dic = """
2
play/A
query/A
""";
        var dictionary = HunspellDictionary.Parse(aff, dic);

        Assert.Contains("play", dictionary.Stem("replay"));
        Assert.Empty(dictionary.Stem("requery"));
    }

    [Fact(DisplayName = "Hunspell Dictionary: FromFile Loads and Parses")]
    public void HunspellDictionary_FromFile_LoadsAndParses()
    {
        var tempDir = RepositoryTemporaryStorage.NewPath("tests", "hunspell_test_");
        try
        {
            Directory.CreateDirectory(tempDir);
            var affPath = Path.Combine(tempDir, "test.aff");
            var dicPath = Path.Combine(tempDir, "test.dic");
            File.WriteAllText(affPath, "SET UTF-8\nSFX D Y 1\nSFX D 0 ing .\n");
            File.WriteAllText(dicPath, "1\nplay/D\n");

            var dictionary = HunspellDictionary.FromFile(affPath, dicPath);

            Assert.Contains("play", dictionary.Stem("playing"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact(DisplayName = "Hunspell Dictionary: FromStream Loads and Parses")]
    public void HunspellDictionary_FromStream_LoadsAndParses()
    {
        var affBytes = System.Text.Encoding.UTF8.GetBytes("SET UTF-8\nSFX D Y 1\nSFX D 0 ing .\n");
        var dicBytes = System.Text.Encoding.UTF8.GetBytes("1\nplay/D\n");

        using var affStream = new MemoryStream(affBytes);
        using var dicStream = new MemoryStream(dicBytes);

        var dictionary = HunspellDictionary.FromStream(affStream, dicStream);

        Assert.Contains("play", dictionary.Stem("playing"));
    }

    [Fact(DisplayName = "Hunspell Dictionary: Morphological Tags Do Not Break Parsing")]
    public void HunspellDictionary_MorphologicalTags_DoNotBreakParsing()
    {
        const string aff = """
SET UTF-8
SFX D Y 1
SFX D 0 ing .
""";
        const string dic = """
1
walk/D po:verb is:base
""";
        var dictionary = HunspellDictionary.Parse(aff, dic);

        Assert.Contains("walk", dictionary.Stem("walking"));
    }
}
