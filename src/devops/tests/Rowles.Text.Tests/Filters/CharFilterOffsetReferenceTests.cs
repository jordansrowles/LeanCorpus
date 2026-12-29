using System.Text;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Filters;

namespace Rowles.Text.Tests;

/// <summary>
/// Random text run through random chains of character filters. Whatever the filters remove, add or replace around it,
/// a word they leave alone must keep the offsets it has in the source.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public sealed class CharFilterOffsetReferenceTests
{
    private static readonly string[] s_noise =
        [" ", "  ", "<b>", "</b>", "<a href='x'>", "&amp;", "&nbsp;", "&", "--", "+", "ph", "oe", "\u00e9", "\ud83d\ude00", ".", "\n"];

    private static readonly Dictionary<string, ICharFilter> s_filters = new(StringComparer.Ordinal)
    {
        ["html"] = new HtmlStripCharFilter(),
        ["shorter"] = new MappingCharFilter(new Dictionary<string, string> { ["ph"] = "F", ["\ud83d\ude00"] = "" }),
        ["longer"] = new MappingCharFilter(new Dictionary<string, string> { ["\u00e9"] = "EE", ["+"] = " plus plus " }),
        ["same length"] = new MappingCharFilter(new Dictionary<string, string> { ["oe"] = "OE" }),
        ["pattern removed"] = new PatternReplaceCharFilter("-+", ""),
        ["pattern swapped"] = new PatternReplaceCharFilter(@"(\s)(\.)", "$2$1$2"),
        ["pattern inserted"] = new PatternReplaceCharFilter("(?=<)", " "),
    };

    [Theory(DisplayName = "Char filter offsets: replaced text points to whole characters")]
    [InlineData("\U00010400", "\U00010400", "x y")]
    [InlineData("a\U00010400b", "\U00010400", "xy")]
    [InlineData("\U0001F600\U0001F600", "\U0001F600", "a long smile")]
    [InlineData("so \U0001F600!", ".\U0001F600.", "-:-)")]
    [InlineData("\U0001F600 and \U0001F600", ".", "ab")]
    [InlineData("York", "or", "a b c d")]
    public void ReplacedText_PointsToWholeCharacters(string text, string pattern, string replacement)
    {
        var result = new PatternReplaceCharFilter(pattern, replacement).Filter(text);
        var map = result.OffsetCorrections;
        int previousStart = 0, previousEnd = 0;
        for (int i = 0; i < result.Text.Length; i++)
        {
            int start = map.CorrectStartOffset(i), end = map.CorrectEndOffset(i + 1);
            string where = $"'{result.Text[i]}' at {i} came from {start} to {end}";
            Assert.True(end > start, where);
            Assert.True(start == 0 || !char.IsSurrogatePair(text[start - 1], text[start]), where);
            Assert.True(end == text.Length || !char.IsSurrogatePair(text[end - 1], text[end]), where);
            Assert.True(start >= previousStart && end >= previousEnd, where);
            (previousStart, previousEnd) = (start, end);
        }

        Assert.Equal(text.Length, previousEnd);
    }

    [Theory(DisplayName = "Char filter offsets: words left alone keep their source offsets in every chain")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void WordsLeftAlone_KeepTheirSourceOffsets(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        for (int round = 0; round < 1_000; round++)
        {
            var source = new StringBuilder();
            int words = random.Next(1, 12);
            for (int i = 0; i < words; i++)
            {
                for (int n = random.Next(4); n > 0; n--)
                    source.Append(s_noise[random.Next(s_noise.Length)]);
                source.Append($"[{i}]");
            }
            for (int n = random.Next(4); n > 0; n--)
                source.Append(s_noise[random.Next(s_noise.Length)]);

            string text = source.ToString();
            string[] chain = [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => s_filters.Keys.ElementAt(random.Next(s_filters.Count)))];
            var result = new CharFilterResult(text);
            foreach (string name in chain)
                result = result.Apply(s_filters[name]);

            string where = $"'{text}' through {string.Join(", ", chain)}";
            Assert.Equal(result.Text.Length, result.OffsetCorrections.OutputLength);
            Assert.Equal(text.Length, result.OffsetCorrections.InputLength);
            MatchCollection kept = Regex.Matches(result.Text, @"\[\d+\]", RegexOptions.None, TimeSpan.FromSeconds(5));
            Assert.True(kept.Count == words, $"{where}: {kept.Count} of {words} words are left.");
            foreach (Match word in kept)
            {
                int start = result.OffsetCorrections.CorrectStartOffset(word.Index);
                int end = result.OffsetCorrections.CorrectEndOffset(word.Index + word.Length);
                Assert.True(end >= start && text[start..end] == word.Value, $"{where}: {word.Value} maps to {start} to {end}.");
            }

            // Tokens of replaced text point at what they replace, never outside the source or backwards.
            int previousStart = 0;
            int previousEnd = 0;
            for (int i = 0; i < result.Text.Length; i++)
            {
                int start = result.OffsetCorrections.CorrectStartOffset(i);
                int end = result.OffsetCorrections.CorrectEndOffset(i + 1);
                Assert.True(start >= previousStart && end >= previousEnd && end >= start && end <= text.Length, $"{where}: character {i}");
                previousStart = start;
                previousEnd = end;
            }
        }
    }

    [Fact(DisplayName = "Char filter offsets: a map refuses ranges that are not in order or not in the source")]
    public void Map_RefusesWrongRanges()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => OffsetCorrectionMap.Create(-1, [], []));
        Assert.Throws<ArgumentException>(() => OffsetCorrectionMap.Create(3, [0, 1], [1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => OffsetCorrectionMap.Create(3, [-1], [1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => OffsetCorrectionMap.Create(3, [4], [4]));
        Assert.Throws<ArgumentOutOfRangeException>(() => OffsetCorrectionMap.Create(3, [2], [1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => OffsetCorrectionMap.Create(3, [2], [4]));
        Assert.Throws<ArgumentException>(() => OffsetCorrectionMap.Create(3, [1, 0], [2, 3]));
        Assert.Throws<ArgumentException>(() => OffsetCorrectionMap.Create(3, [0, 0], [3, 2]));
        Assert.Throws<ArgumentOutOfRangeException>(() => OffsetCorrectionMap.Identity(-1));

        Assert.True(OffsetCorrectionMap.Create(2, [0, 1], [1, 2]).IsIdentity);
        Assert.False(OffsetCorrectionMap.Create(3, [0, 1], [1, 2]).IsIdentity);
        Assert.False(OffsetCorrectionMap.Create(2, [0, 0], [1, 2]).IsIdentity);

        OffsetCorrectionMap map = OffsetCorrectionMap.Create(5, [1, 3], [2, 5]);
        Assert.Equal([1, 3, 5], Enumerable.Range(0, 3).Select(map.CorrectStartOffset));
        Assert.Equal([0, 2, 5], Enumerable.Range(0, 3).Select(map.CorrectEndOffset));
        Assert.Throws<ArgumentOutOfRangeException>(() => map.CorrectStartOffset(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => map.CorrectEndOffset(-1));
        Assert.Throws<ArgumentException>(() => map.Compose(OffsetCorrectionMap.Identity(4)));
    }
}
