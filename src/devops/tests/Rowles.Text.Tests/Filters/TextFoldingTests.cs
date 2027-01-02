#pragma warning disable CS0618 // The obsolete accent filter is tested until it is removed.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Rowles.LeanCorpus.Tests.Folding;

namespace Rowles.Text.Tests.Filters;

/// <summary>Checks what each folding does, against examples written by hand and rules that hold for every character.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public sealed class TextFoldingTests
{
    private static readonly TextFolding[] s_presets =
        [TextFolding.General, TextFolding.AccentsOnly, TextFolding.German, TextFolding.Spanish, TextFolding.SwedishAndFinnish, TextFolding.DanishAndNorwegian];

    #region Examples

    [Theory(DisplayName = "Text folding: general")]
    // Accents in Latin, Greek and Cyrillic letters.
    [InlineData("café", "cafe")]
    [InlineData("CAFÉ", "CAFE")]
    [InlineData("Tŷ Newydd", "Ty Newydd")]
    [InlineData("Nguyễn", "Nguyen")]
    [InlineData("příliš žluťoučký", "prilis zlutoucky")]
    [InlineData("λόγος", "λογοσ")]
    [InlineData("ΛΌΓΟΣ", "ΛΟΓΟΣ")]
    [InlineData("ἄνθρωπος", "ανθρωποσ")]
    [InlineData("ᾠδῇ", "ωδη")]
    [InlineData("προϊόν", "προιον")]
    [InlineData("ёлка", "елка")]
    [InlineData("замо\u0301к", "замок")]
    // Letters without a decomposition.
    [InlineData("Straße", "Strasse")]
    [InlineData("STRAẞE", "STRASSE")]
    [InlineData("smørrebrød", "smorrebrod")]
    [InlineData("Łódź", "Lodz")]
    [InlineData("Đà Nẵng", "Da Nang")]
    [InlineData("œuvre", "oeuvre")]
    [InlineData("Þórður", "THordur")]
    [InlineData("ıssız", "issiz")]
    [InlineData("i\u0307stanbul", "istanbul")]
    [InlineData("ǿ", "o")]
    // Joined, shaped and full-width letters.
    [InlineData("ﬁsh and ﬄoat", "fish and ffloat")]
    [InlineData("ĳsberg", "ijsberg")]
    [InlineData("ＹＯＲＫ１", "YORK1")]
    [InlineData("ｶﾞｽ", "ガス")]
    [InlineData("ﻣﺤﻤﺪ", "محمد")]
    [InlineData("ﷴ", "محمد")]
    // Vowel marks of Arabic and Hebrew, and the stretching character. Madda and hamza stay.
    [InlineData("مُحَمَّد", "محمد")]
    [InlineData("مـحـمـد", "محمد")]
    [InlineData("قُرْآن", "قرآن")]
    [InlineData("سُؤَال", "سؤال")]
    [InlineData("שָׁלוֹם", "שלום")]
    // Signs that stand for a letter.
    [InlineData("µ", "μ")]
    [InlineData("\u2126", "Ω")]
    [InlineData("\u212A", "K")]
    public void General_Examples(string text, string expected) => AssertFolds(TextFolding.General, text, expected);

    [Theory(DisplayName = "Text folding: general keeps what makes another word")]
    [InlineData("")]
    [InlineData("York 1984")]
    [InlineData("война")] // Russian war, where й is a letter.
    [InlineData("कुल")] // Hindi total; without its mark it is yesterday.
    [InlineData("हिन्दी")]
    [InlineData("ผิด")] // Thai wrong; without its mark it is fry.
    [InlineData("ที่นี่")]
    [InlineData("ガス")] // Japanese gas; without its mark it is dregs.
    [InlineData("한국어")]
    [InlineData("မြန်မာ")]
    [InlineData("ភាសាខ្មែរ")]
    [InlineData("北京")]
    [InlineData("x²")]
    [InlineData("½")]
    [InlineData("👩🏽‍🚀")]
    [InlineData("\u0301")] // An accent without a letter.
    [InlineData("\u064E\u0652")] // Vowel marks only.
    public void General_KeepsText(string text) => Assert.Same(text, TextFolding.General.Fold(text));

    [Theory(DisplayName = "Text folding: words that are written in two ways")]
    [InlineData("german", "Müller", "Mueller", "Muller")]
    [InlineData("german", "MÜLLER", "MUELLER", "MULLER")]
    [InlineData("german", "Größe", "Groesse", "Grosse")]
    [InlineData("german", "Häuser", "Haeuser", "Hauser")]
    [InlineData("german", "Bo\u0308e", "Böe", "Boee")]
    [InlineData("swedish-finnish", "Malmö", "Malmo\u0308", "ＭalmÖ|malmö")]
    public void TwoSpellings_AreOneWord(string preset, params string[] words)
    {
        TextFolding folding = s_presets.Single(each => each.Identity!.Contains($"/{preset}/", StringComparison.Ordinal));
        string first = folding.Fold(words[0]);
        Assert.Equal(first, folding.Fold(words[1]));
        if (!words[2].Contains('|'))
            Assert.Equal(first, folding.Fold(words[2]));
    }

    [Fact(DisplayName = "Text folding: marks that stay are put in one order, and mixed text is folded once")]
    public void Fold_MarksThatStay()
    {
        // The Hindi dot and the sign that joins two letters, in the wrong order.
        Assert.Equal("ड\u093C\u094D", TextFolding.General.Fold("ड\u094D\u093C"));
        // A Thai tone mark typed before the vowel below the letter.
        Assert.Equal("ก\u0E38\u0E48", TextFolding.General.Fold("ก\u0E48\u0E38"));
        Assert.Equal("Saue", TextFolding.German.Fold("Säue"));
        Assert.Equal("Saue", TextFolding.German.Fold("Sa\u0308ue"));
        Assert.Equal("Muller \u1000\u102E", TextFolding.German.Fold("Mueller \u1000\u102E"));
    }

    [Theory(DisplayName = "Text folding: German keeps an e that belongs to the word")]
    [InlineData("neue")]
    [InlineData("Quelle")]
    [InlineData("Bauer")]
    [InlineData("Steuer")]
    [InlineData("Eier")]
    [InlineData("Idee")]
    public void German_KeepsOtherLetters(string word) => Assert.Same(word, TextFolding.German.Fold(word));

    [Fact(DisplayName = "Text folding: the language presets keep their own letters only")]
    public void Presets_KeepTheirLetters()
    {
        AssertFolds(TextFolding.Spanish, "el niño comió en Ñuñoa", "el niño comio en Ñuñoa");
        AssertFolds(TextFolding.Spanish, "pingüino", "pinguino");
        AssertFolds(TextFolding.SwedishAndFinnish, "Räksmörgås på café Ø", "Räksmörgås på cafe O");
        AssertFolds(TextFolding.SwedishAndFinnish, "hääyöaie", "hääyöaie");
        AssertFolds(TextFolding.DanishAndNorwegian, "Blåbærgrød på café i Malmö", "Blåbærgrød på cafe i Malmo");
        AssertFolds(TextFolding.DanishAndNorwegian, "ǿ ǽ ǻ", "ø æ å");
        AssertFolds(TextFolding.German, "Käse", "Kase");
        foreach (TextFolding folding in s_presets.Where(static each => each != TextFolding.AccentsOnly))
            AssertFolds(folding, "λόγος йод", "λογοσ йод");
    }

    [Fact(DisplayName = "Text folding: letters can be kept")]
    public void Keep_LeavesLettersAlone()
    {
        TextFolding turkish = TextFolding.General.Keep("çğı").Keep("O\u0308Ş");

        AssertFolds(turkish, "çığ ÖĞŞ âü", "çığ ÖĞŞ au");
        Assert.Null(turkish.Identity);
        AssertFolds(TextFolding.General, "ç", "c");
        AssertFolds(TextFolding.AccentsOnly.Keep("å"), "å ä", "å a");
        Assert.Throws<ArgumentNullException>(() => TextFolding.General.Keep(null!));
        foreach (string wrong in new[] { "", "1", "a b", "\uD800", "\u0301", "ñ\u0323\u0302" })
            Assert.Throws<ArgumentException>(() => TextFolding.General.Keep(wrong));
    }

    [Theory(DisplayName = "Text folding: half a surrogate pair is kept, and long text is folded whole")]
    [InlineData("é\uD800é", "e\uD800e")]
    [InlineData("\uDC00é", "\uDC00e")]
    [InlineData("e\u0301\uD835", "e\uD835")]
    [InlineData("é\U0001F600é", "e\U0001F600e")]
    public void Fold_AwkwardText(string text, string expected)
    {
        foreach (TextFolding folding in s_presets)
        {
            Assert.Equal(expected, folding.Fold(text));
            foreach (int length in new[] { 127, 128, 129, 5000 })
                Assert.Equal(new string('x', length) + expected + "x", folding.Fold(new string('x', length) + text + "x"));
        }
    }

    #endregion

    #region Every character

    /// <summary>
    /// The accent filter and <see cref="string.Normalize()"/> use the Unicode data of .NET and of the operating system,
    /// which have no rules for characters that are newer than they are. Windows has older data than most Linux systems.
    /// </summary>
    private static bool IsKnownToTheSystem(int character, int combiningClass, string decomposition)
    {
        if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.OtherNotAssigned)
            return false;
        string letter = char.ConvertFromUtf32(character);
        if (decomposition.Length > 0 && !decomposition.StartsWith('<'))
            return letter.Normalize(NormalizationForm.FormD) != letter;
        // U+0345 has the highest class, so every other mark with a class moves in front of it.
        return combiningClass is 0 or 240 || !$"a\u0345{letter}".IsNormalized(NormalizationForm.FormD);
    }

    [Fact(DisplayName = "Text folding: accents only gives the terms of the accent filter for every character")]
    public void AccentsOnly_EqualsAccentFoldingFilter()
    {
        var differences = new List<string>();
        foreach (var (character, category, combiningClass, decomposition) in UnicodeFiles.ReadCharacters())
        {
            if (category == "Cs" || !IsKnownToTheSystem(character, combiningClass, decomposition))
                continue;
            string letter = char.ConvertFromUtf32(character);
            foreach (string text in new[] { letter, "a" + letter, "a\u0323" + letter + "\u0301" })
            {
                string expected = AccentFoldingFilter.Fold(text), actual = TextFolding.AccentsOnly.Fold(text);
                if (expected.Length > 0 && expected != actual)
                    differences.Add($"U+{character:X4} in {text}: {expected}, {actual}");
            }
        }

        Assert.Empty(differences);
    }

    [Fact(DisplayName = "Text folding: every character gives the same in every form, and a second folding changes nothing")]
    public void EveryCharacter_FoldsTheSameInEveryForm()
    {
        var differences = new List<string>();
        foreach (var (character, category, _, _) in UnicodeFiles.ReadCharacters())
        {
            if (category == "Cs")
                continue;
            string letter = char.ConvertFromUtf32(character);
            var parts = new List<int>();
            Rowles.LeanCorpus.Analysis.Folding.UnicodeFolding.Decompose(character, parts);
            string decomposed = string.Concat(parts.Select(char.ConvertFromUtf32));
            foreach (TextFolding folding in s_presets)
            {
                string folded = folding.Fold(letter);
                // A text of marks only stays as it is written, so its forms stay different.
                bool isMark = category[0] == 'M' && folded == letter;
                bool isWrong = folded.Length == 0 || (!isMark && folding.Fold(decomposed) != folded) || folding.Fold(folded) != folded
                    || folding.Fold($"x{decomposed}x") != folding.Fold($"x{letter}x");
                // German removes an e after a, o or u, also one that came from æ or œ. That is documented.
                if (isWrong && !(folding == TextFolding.German && folded.ToLowerInvariant() is "ae" or "oe"))
                    differences.Add($"{folding} U+{character:X4} {letter}: {folded}");
            }
        }

        Assert.Empty(differences);
    }

    [Fact(DisplayName = "Text folding: random mixtures of letters and marks give the same in every form")]
    public void RandomText_FoldsTheSameInEveryForm()
    {
        int[] special = [.. UnicodeFiles.ReadCharacters()
            .Where(static each => (each.Category[0] == 'M' || each.Decomposition.Length > 0) && IsKnownToTheSystem(each.Character, each.Class, each.Decomposition))
            .Select(static each => each.Character)];
        int[] marks = [.. special.Where(static each => CharUnicodeInfo.GetUnicodeCategory(each) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)];
        string[] letters = ["a", "u", "e", "o", "ß", "ø", "я", "и", "ς", "α", "م", "ש", "ก", "ड", "カ", "ᄀ", "ᅡ", "ᆨ", "가"];
        const int seed = 20261230;
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        for (int round = 0; round < 200_000; round++)
        {
            var text = new StringBuilder();
            for (int length = random.Next(1, 7); length > 0; length--)
            {
                text.Append(random.Next(4) switch
                {
                    0 => letters[random.Next(letters.Length)],
                    1 => char.ConvertFromUtf32(special[random.Next(special.Length)]),
                    2 => char.ConvertFromUtf32(random.Next(0x0300, 0x0370)),
                    _ => char.ConvertFromUtf32(marks[random.Next(marks.Length)]),
                });
            }
            string typed = text.ToString(), decomposed = typed.Normalize(NormalizationForm.FormD);
            string accents = AccentFoldingFilter.Fold(typed);
            if (accents.Length > 0)
                Assert.True(accents == TextFolding.AccentsOnly.Fold(typed), $"{Show(typed)} gives {Show(TextFolding.AccentsOnly.Fold(typed))}, and {Show(accents)} with the accent filter");
            foreach (TextFolding folding in s_presets)
            {
                string folded = folding.Fold(typed);
                // A text of marks that are all removed stays as it is written.
                if (folded != typed || folding.Fold(decomposed) != decomposed)
                    Assert.True(folded == folding.Fold(decomposed), $"{folding}: {Show(typed)} gives {Show(folded)}, and {Show(decomposed)} gives {Show(folding.Fold(decomposed))}");
            }
        }
    }

    private static string Show(string text) => string.Join(' ', text.EnumerateRunes().Select(static each => each.Value.ToString("X4", CultureInfo.InvariantCulture)));

    [Fact(DisplayName = "Text folding: a changed result needs a new version")]
    public void Results_BelongToTheVersion()
    {
        // When this fails, the folding gives other terms. Raise the version in TextFolding, and write the new line here.
        Dictionary<string, string> expected = new(StringComparer.Ordinal)
        {
            ["rowles-folding/general/1.0.0"] = "7d5f1ca52fad0265",
            ["rowles-folding/accents-only/1.0.0"] = "cd3767371bf6b338",
            ["rowles-folding/german/1.0.0"] = "1eae5b208f68bd89",
            ["rowles-folding/spanish/1.0.0"] = "b320f9345158f88a",
            ["rowles-folding/swedish-finnish/1.0.0"] = "9842425f2cb56025",
            ["rowles-folding/danish-norwegian/1.0.0"] = "9e9841a0e9fe7e69",
        };

        var actual = s_presets.ToDictionary(static each => each.Identity!, static each =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (character, category, _, _) in UnicodeFiles.ReadCharacters())
            {
                if (category != "Cs")
                    hash.AppendData(Encoding.UTF8.GetBytes(each.Fold(char.ConvertFromUtf32(character)) + each.Fold("u" + char.ConvertFromUtf32(character) + "e\u0301") + "\n"));
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
        });
        Assert.Equal(expected.Select(static each => $"{each.Key} {each.Value}"), actual.Select(static each => $"{each.Key} {each.Value}"));
    }

    #endregion

    #region The filter

    [Fact(DisplayName = "Text folding filter: folds each word, and can keep the original")]
    public void Filter_FoldsWords()
    {
        var plain = new Analyser(new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter());
        var both = new Analyser(new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter(TextFolding.Spanish, keepOriginal: true));

        Assert.Equal(["cafe", "in", "york"], Words(plain, "Café in York"));
        Assert.Equal(["cafe:1:0-4", "café:0:0-4", "año:1:5-8", "york:1:9-13"], Describe(both, "Café año York"));
        Assert.Same(TextFolding.General, new TextFoldingFilter().Folding);
        Assert.Throws<ArgumentNullException>(() => new TextFoldingFilter(null!));
    }

    [Fact(DisplayName = "Text folding filter: prepares wildcard text")]
    public void Filter_PreparesWildcardText()
    {
        var analyser = new Analyser(new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter());

        Assert.True(analyser.TryNormalise("ΛΌΓ", out string normalised));
        Assert.Equal("λογ", normalised);
        Assert.False(new TextFoldingFilter().TryNormalise("", out _));
    }

    private static string[] Words(Analyser analyser, string text) => [.. Describe(analyser, text).Select(static word => word.Split(':')[0])];

    private static string[] Describe(Analyser analyser, string text)
    {
        var sink = new MaterialisingTokenSink();
        analyser.Analyse(text, sink);
        return [.. sink.Tokens.Select(static token => $"{token.Text}:{token.PositionIncrement}:{token.StartOffset}-{token.EndOffset}")];
    }

    #endregion

    /// <summary>Checks the text as given, and with its accents typed as separate characters.</summary>
    private static void AssertFolds(TextFolding folding, string text, string expected)
    {
        Assert.Equal(expected, folding.Fold(text));
        Assert.Equal(expected, folding.Fold(text.Normalize(NormalizationForm.FormD)));
        if (folding != TextFolding.German)
            Assert.Equal(expected, folding.Fold(expected));
    }
}
