using System.Text;
using Rowles.LeanCorpus.Search;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Every edit distance method compared with the textbook table, for random pairs of all lengths.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class LevenshteinReferenceTests
{
    [Theory(DisplayName = "Levenshtein: Every method matches the textbook table")]
    [InlineData(1, 0, 8)]
    [InlineData(2, 1, 12)]
    [InlineData(3, 55, 70)]
    [InlineData(4, 250, 262)]
    public void EveryMethod_MatchesTheTextbookTable(int seed, int shortest, int longest)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        for (int round = 0; round < (longest > 200 ? 60 : 1_500); round++)
        {
            string a = Word(random, random.Next(shortest, longest + 1));
            string b = random.Next(3) == 0 ? Word(random, random.Next(shortest, longest + 1)) : Edit(random, a, random.Next(5));
            int expected = Table(a, b);
            byte[] first = Encoding.ASCII.GetBytes(a);
            byte[] second = Encoding.ASCII.GetBytes(b);
            string where = $"'{a}' and '{b}'";
            Assert.Equal((where, expected), (where, LevenshteinDistance.Compute(a, b)));
            Assert.Equal((where, expected), (where, LevenshteinDistance.ComputeAscii(first, second)));
            for (int maximum = 0; maximum < 5; maximum++)
            {
                int bounded = Math.Min(expected, maximum + 1);
                where = $"'{a}' and '{b}', at most {maximum}";
                Assert.Equal((where, bounded), (where, LevenshteinDistance.ComputeBounded(a, b, maximum)));
                Assert.Equal((where, bounded), (where, LevenshteinDistance.ComputeAsciiBounded(first, second, maximum)));
            }
        }
    }

    [Theory(DisplayName = "Levenshtein: A letter of two UTF-16 characters is one letter")]
    [InlineData("", "😀", 1)]
    [InlineData("a", "😀", 1)]
    [InlineData("😀", "😁", 1)]
    [InlineData("a😀b", "ab", 1)]
    [InlineData("😀😀", "ab", 2)]
    [InlineData("😀a", "a😀", 2)]
    [InlineData("𠀀中", "𠀀国", 1)]
    [InlineData("\ud83d", "\ud83e", 0)]
    public void ALetterOfTwoCharacters_IsOneLetter(string a, string b, int expected)
    {
        foreach (var (left, right) in new[] { (a, b), (b, a) })
        {
            Assert.Equal(expected, LevenshteinDistance.Compute(left, right));
            for (int maximum = 0; maximum < 4; maximum++)
                Assert.Equal(Math.Min(expected, maximum + 1), LevenshteinDistance.ComputeBounded(left, right, maximum));
        }
    }

    [Fact(DisplayName = "Levenshtein: The byte methods refuse text that is not ASCII")]
    public void ByteMethods_RefuseTextThatIsNotAscii()
    {
        byte[] plain = "abc"u8.ToArray();
        foreach (byte value in new byte[] { 0x80, 0xC3, 0xFF })
        {
            byte[] other = [(byte)'a', value, (byte)'c'];
            foreach (var (a, b) in new[] { (plain, other), (other, plain) })
            {
                Assert.Equal(-1, LevenshteinDistance.ComputeAscii(a, b));
                Assert.Equal(-1, LevenshteinDistance.ComputeAsciiBounded(a, b, 3));
            }
        }
        Assert.Equal(1, LevenshteinDistance.ComputeAscii(plain, "ab\u007f"u8));
    }

    private static string Word(Random random, int length)
        => string.Create(length, random, static (span, source) =>
        {
            foreach (ref char value in span)
                value = (char)('a' + source.Next(3));
        });

    private static string Edit(Random random, string word, int edits)
    {
        var result = new StringBuilder(word);
        for (int i = 0; i < edits; i++)
        {
            int at = random.Next(result.Length + 1);
            if (random.Next(3) == 0 || at == result.Length)
                result.Insert(at, (char)('a' + random.Next(3)));
            else if (random.Next(2) == 0)
                result.Remove(at, 1);
            else
                result[at] = 'z';
        }
        return result.ToString();
    }

    private static int Table(string a, string b)
    {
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
