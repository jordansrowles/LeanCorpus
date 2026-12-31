using System.Text;
using Rowles.LeanCorpus.Codecs.Fst;
using static Rowles.LeanCorpus.Tests.Core.Fixtures.EditDistanceTable;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>Checks which words the Levenshtein automaton accepts, and what it costs to build.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class LevenshteinConstructionTests
{
    // Letters of one to four UTF-8 bytes. Many share their first bytes, so a mix-up between two of them shows.
    private static readonly Rune[] Letters = "abz~éèêøλμ中丨丩国𠀀𠀁𠁀😀".EnumerateRunes().ToArray();

    [Theory(DisplayName = "Levenshtein Automaton: The edits are counted in letters, for words of every length")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [Technique(TestTechnique.PropertyBased)]
    public void TheEditsAreCountedInLetters(int maxEdits)
    {
        var random = new Random(90481); // NOSONAR: S2245, repeatable test data.
        foreach (int length in new[] { 0, 1, 2, 3, 6, 20, 21, 31, 40, 63, 64, 65 })
        {
            Rune[] term = Enumerable.Range(0, length).Select(_ => Letters[random.Next(Letters.Length)]).ToArray();
            var automaton = new LevenshteinAutomaton(Text(term), maxEdits);
            for (int sample = 0; sample < 200; sample++)
            {
                List<Rune> word = [.. term];
                for (int edit = 0; edit < sample % (maxEdits + 3); edit++)
                {
                    int position = random.Next(word.Count + 1);
                    Rune letter = Letters[random.Next(Letters.Length)];
                    switch (random.Next(4))
                    {
                        case 0: word.Insert(position, letter); break;
                        case 1 when position < word.Count: word.RemoveAt(position); break;
                        case 2 when position < word.Count: word[position] = letter; break;
                        case 3 when position + 1 < word.Count: (word[position], word[position + 1]) = (word[position + 1], word[position]); break;
                    }
                }

                int expected = Distance(term, word);
                int state = Walk(automaton, Encoding.UTF8.GetBytes(Text(word)));
                string where = $"'{Text(term)}' and '{Text(word)}', at most {maxEdits}";
                Assert.True(expected <= maxEdits == automaton.IsAccept(state), where);
                if (expected <= maxEdits)
                {
                    Assert.Equal((where, expected), (where, automaton.MinDistance(state)));
                    Assert.True(automaton.CanMatch(state), where);
                }
            }
        }
    }

    [Theory(DisplayName = "Levenshtein Automaton: One changed letter is one edit, whatever the letter")]
    [InlineData("search")]
    [InlineData("café")]
    [InlineData("θάλασσα")]
    [InlineData("图书馆")]
    [InlineData("a𠀀😀")]
    public void OneChangedLetter_IsOneEdit(string text)
    {
        Rune[] term = [.. text.EnumerateRunes()];
        var one = new LevenshteinAutomaton(text, 1);
        var none = new LevenshteinAutomaton(text, 0);
        // The first and last letters of each length in UTF-8 too.
        IEnumerable<Rune> letters = Letters.Concat(new[] { 0x00, 0x7F, 0x80, 0x7FF, 0x800, 0xD7FF, 0xE000, 0xFFFF, 0x10000, 0x10FFFF }.Select(static value => new Rune(value)));
        foreach (Rune letter in letters)
        {
            for (int position = 0; position < term.Length; position++)
            {
                Rune[] word = [.. term];
                word[position] = letter;
                bool same = term[position] == letter;
                byte[] bytes = Encoding.UTF8.GetBytes(Text(word));
                int state = Walk(one, bytes);
                Assert.True(one.IsAccept(state), Text(word));
                Assert.Equal(same ? 0 : 1, one.MinDistance(state));
                Assert.Equal(same, none.IsAccept(Walk(none, bytes)));
            }
        }
    }

    [Fact(DisplayName = "Levenshtein Automaton: Half a letter is never a match")]
    public void HalfALetter_IsNeverAMatch()
    {
        foreach (string text in new[] { "é", "中", "𠀀", "中国", "a" })
        {
            var automaton = new LevenshteinAutomaton(text, 2);
            foreach (Rune letter in Letters.Where(static letter => letter.Utf8SequenceLength > 1))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(letter.ToString());
                for (int length = 1; length < bytes.Length; length++)
                {
                    int state = Walk(automaton, bytes.AsSpan(0, length));
                    Assert.False(automaton.IsAccept(state), $"{length} bytes of {letter}");
                    Assert.Equal(int.MaxValue, automaton.MinDistance(state));
                }
            }
        }
    }

    [Fact(DisplayName = "Levenshtein Automaton: UTF-8 and text give the same automaton")]
    public void Utf8AndText_GiveTheSameAutomaton()
    {
        var fromText = new LevenshteinAutomaton("größe😀", 2);
        var fromBytes = new LevenshteinAutomaton("größe😀"u8, 2);
        foreach (string word in new[] { "größe😀", "grosse😀", "grösse", "große", "grö", "中" })
        {
            byte[] bytes = Encoding.UTF8.GetBytes(word);
            int state = Walk(fromText, bytes);
            Assert.Equal(state, Walk(fromBytes, bytes));
        }
    }

    [Theory(DisplayName = "Levenshtein Automaton: Two swapped neighbours are one edit")]
    [InlineData("search", "saerch", 1)]
    [InlineData("search", "esarch", 1)]
    [InlineData("search", "searhc", 1)]
    [InlineData("search", "saecrh", 2)]
    [InlineData("search", "seacrhs", 2)]
    [InlineData("图书馆", "图馆书", 1)]
    [InlineData("a𠀀😀", "a😀𠀀", 1)]
    [InlineData("search", "sraech", 2)]
    [InlineData("ab", "bca", 3)]
    [InlineData("aa", "aa", 0)]
    public void TwoSwappedNeighbours_AreOneEdit(string term, string word, int expected)
    {
        for (int maxEdits = 0; maxEdits <= 3; maxEdits++)
        {
            var automaton = new LevenshteinAutomaton(term, maxEdits);
            int state = Walk(automaton, Encoding.UTF8.GetBytes(word));
            Assert.Equal(expected <= maxEdits ? expected : int.MaxValue, automaton.MinDistance(state));
        }
    }

    [Theory(DisplayName = "Levenshtein Automaton: Every short word has the edits of the textbook table")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void EveryShortWord_HasTheEditsOfTheTable(int maxEdits)
    {
        string[] words = [""];
        for (int length = 0; length < 5; length++)
            words = [.. words.Concat(words.SelectMany(static word => "abc".Select(letter => word + letter))).Distinct()];
        foreach (string term in words.Where(static term => term.Length < 5))
        {
            var automaton = new LevenshteinAutomaton(term, maxEdits);
            foreach (string word in words)
            {
                int expected = Distance(term, word);
                int state = Walk(automaton, Encoding.UTF8.GetBytes(word));
                Assert.Equal((term, word, expected <= maxEdits ? expected : int.MaxValue), (term, word, automaton.MinDistance(state)));
            }
        }
    }

    [Theory(DisplayName = "Levenshtein Automaton: A long word does not need large tables")]
    [InlineData("zzzzfuzzycache-nohit-00000000")]
    [InlineData("προγραμματιστικός-περιβάλλον")]
    public void ALongWord_DoesNotNeedLargeTables(string term)
    {
        _ = new LevenshteinAutomaton(term, 2);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var automaton = new LevenshteinAutomaton(term, 2);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 200_000, $"Construction allocated {allocated:N0} bytes; the most allowed is 200,000.");
        GC.KeepAlive(automaton);
    }

    private static int Walk(LevenshteinAutomaton automaton, ReadOnlySpan<byte> bytes)
    {
        int state = automaton.Start;
        foreach (byte value in bytes)
            state = automaton.Step(state, value);
        return state;
    }

    private static string Text(IEnumerable<Rune> letters) => string.Concat(letters.Select(static letter => letter.ToString()));
}
