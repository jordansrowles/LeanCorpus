using System.Globalization;
using System.Text;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Tokenisers;

namespace Rowles.Text.Tests;

[Category(TestCategory.Unit)]
[Area(TestArea.Tokenisers)]
public sealed class ScriptDictionaryTokeniserTests
{
    // Per script: four letters, a mark, the sign that joins letters (or another mark) and a digit.
    private static readonly Dictionary<DictionaryScript, string> Characters = new()
    {
        [DictionaryScript.Thai] = "\u0E01\u0E02\u0E04\u0E07\u0E34\u0E48\u0E51",
        [DictionaryScript.Lao] = "\u0E81\u0E82\u0E84\u0E87\u0EB4\u0EC8\u0ED1",
        [DictionaryScript.Myanmar] = "\u1000\u1001\u1002\u1003\u102D\u1039\u1041",
        [DictionaryScript.Khmer] = "\u1780\u1781\u1782\u1783\u17B7\u17D2\u17E1",
    };

    [Theory(DisplayName = "Script dictionary tokeniser: Random text splits as a plain search over all splits does")]
    [InlineData(DictionaryScript.Thai, 11)]
    [InlineData(DictionaryScript.Lao, 12)]
    [InlineData(DictionaryScript.Myanmar, 13)]
    [InlineData(DictionaryScript.Khmer, 14)]
    public void RandomText_SplitsLikeTheReference(DictionaryScript script, int seed)
    {
        string characters = Characters[script];
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        for (int round = 0; round < 100; round++)
        {
            var words = Enumerable.Range(0, random.Next(1, 12)).Select(_ => Run(random.Next(1, 5), 6)).ToHashSet(StringComparer.Ordinal);
            var tokeniser = new ScriptDictionaryTokeniser(script, words);
            for (int text = 0; text < 20; text++)
            {
                var input = new StringBuilder();
                var expected = new List<string>();
                for (int part = random.Next(1, 4); part > 0; part--)
                {
                    string run = Run(random.Next(1, text == 0 ? 70 : 14), 7);
                    expected.AddRange(Split(run, words));
                    input.Append(run);
                    if (random.Next(2) == 0)
                    {
                        input.Append(" leeds ");
                        expected.Add("leeds");
                    }
                    else
                    {
                        input.Append(' ');
                    }
                }

                var sink = new MaterialisingTokenSink();
                tokeniser.Tokenise(input.ToString(), sink);
                Assert.Equal(expected, sink.Tokens.Select(static token => token.Text));
                Assert.All(sink.Tokens, token =>
                {
                    Assert.Equal(token.Text, input.ToString(token.StartOffset, token.EndOffset - token.StartOffset));
                    Assert.Equal(token.Text == "leeds" ? Token.DefaultType : ScriptDictionaryTokeniser.GetTokenType(script), token.Type);
                });
            }
        }

        string Run(int length, int kinds) => string.Create(length, 0, (span, _) =>
        {
            foreach (ref char c in span)
                c = characters[random.Next(kinds)];
        });
    }

    [Theory(DisplayName = "Script dictionary tokeniser: Letters, marks and digits of the script belong to its words, and nothing else")]
    [InlineData(DictionaryScript.Thai, new[] { 0x0E00, 0x0E7F })]
    [InlineData(DictionaryScript.Lao, new[] { 0x0E80, 0x0EFF })]
    [InlineData(DictionaryScript.Myanmar, new[] { 0x1000, 0x109F, 0xA9E0, 0xA9FF, 0xAA60, 0xAA7F })]
    [InlineData(DictionaryScript.Khmer, new[] { 0x1780, 0x17FF, 0x19E0, 0x19FF })]
    public void EveryCharacter_BelongsToOneScript(DictionaryScript script, int[] ranges)
    {
        var tokeniser = new ScriptDictionaryTokeniser(script, [Characters[script][..1]]);
        for (int code = 0; code <= char.MaxValue; code++)
        {
            char c = (char)code;
            bool expected = ranges.Chunk(2).Any(range => code >= range[0] && code <= range[1])
                && "Lo Lm Mn Mc Me Nd Cf".Contains(Abbreviation(c), StringComparison.Ordinal);
            var sink = new MaterialisingTokenSink();
            tokeniser.Tokenise([c], sink);
            bool actual = sink.Tokens.Any(token => token.Type == ScriptDictionaryTokeniser.GetTokenType(script));
            Assert.True(expected == actual, $"U+{code:X4} is {(actual ? "" : "not ")}part of a word.");
        }
    }

    [Fact(DisplayName = "Script dictionary tokeniser: Missing input and unknown scripts are refused")]
    public void InvalidArguments_AreRefused()
    {
        var tokeniser = new ScriptDictionaryTokeniser(DictionaryScript.Thai, ["\u0E01"]);
        Assert.Throws<ArgumentNullException>("sink", () => tokeniser.Tokenise("", null!));
        Assert.Throws<ArgumentException>("path", () => ScriptDictionaryTokeniser.FromFile(DictionaryScript.Thai, " "));
        Assert.Throws<ArgumentException>("words", () => new ScriptDictionaryTokeniser(DictionaryScript.Thai, [" "]));
        Assert.Throws<ArgumentOutOfRangeException>("script", () => new ScriptDictionaryTokeniser((DictionaryScript)9, ["\u0E01"]));
        Assert.Throws<ArgumentOutOfRangeException>("script", () => ScriptDictionaryTokeniser.GetTokenType((DictionaryScript)9));
    }

    /// <summary>
    /// The split with the least text outside the words, then with the fewest tokens, then with the longest first piece. Pieces
    /// outside the words that follow each other are one token.
    /// </summary>
    private static List<string> Split(string run, HashSet<string> words)
    {
        var elements = Clusters(run);
        var best = new (int Unknown, int Tokens, bool Known, int Length)[elements.Count + 1];
        for (int first = elements.Count - 1; first >= 0; first--)
        {
            best[first] = Enumerable.Range(1, elements.Count - first)
                .Select(length => (Text: string.Concat(elements.Skip(first).Take(length)), Length: length))
                .SelectMany(piece => new[] { true, false }, static (piece, known) => (piece.Text, piece.Length, Known: known))
                .Where(piece => piece.Known ? words.Contains(piece.Text) : piece.Length == 1)
                .Select(piece =>
                {
                    int following = first + piece.Length;
                    bool joins = !piece.Known && following < elements.Count && !best[following].Known;
                    return (Unknown: best[following].Unknown + (piece.Known ? 0 : piece.Text.Length),
                        Tokens: best[following].Tokens + (joins ? 0 : 1), piece.Known, piece.Length);
                })
                .OrderBy(static choice => choice.Unknown).ThenBy(static choice => choice.Tokens).ThenByDescending(static choice => choice.Length)
                .First();
        }

        var tokens = new List<string>();
        bool open = false;
        for (int at = 0; at < elements.Count; at += best[at].Length)
        {
            string piece = string.Concat(elements.Skip(at).Take(best[at].Length));
            if (open && !best[at].Known)
                tokens[^1] += piece;
            else
                tokens.Add(piece);
            open = !best[at].Known;
        }

        return tokens;
    }

    private static List<string> Clusters(string run)
    {
        var clusters = new List<string>();
        foreach (char c in run)
        {
            if (clusters.Count > 0 && ("Mn Mc Me Cf".Contains(Abbreviation(c), StringComparison.Ordinal) || clusters[^1][^1] is '\u1039' or '\u17D2'))
                clusters[^1] += c;
            else
                clusters.Add($"{c}");
        }

        return clusters;
    }

    private static string Abbreviation(char c) => CharUnicodeInfo.GetUnicodeCategory(c) switch
    {
        UnicodeCategory.OtherLetter => "Lo",
        UnicodeCategory.ModifierLetter => "Lm",
        UnicodeCategory.NonSpacingMark => "Mn",
        UnicodeCategory.SpacingCombiningMark => "Mc",
        UnicodeCategory.EnclosingMark => "Me",
        UnicodeCategory.DecimalDigitNumber => "Nd",
        UnicodeCategory.Format => "Cf",
        _ => "other",
    };
}
