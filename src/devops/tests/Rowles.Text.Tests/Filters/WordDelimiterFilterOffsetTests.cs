using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;

namespace Rowles.Text.Tests.Filters;

/// <summary>Verifies where <see cref="WordDelimiterFilter"/> places the parts of a token in the source text.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public sealed class WordDelimiterFilterOffsetTests
{
    [Theory(DisplayName = "WordDelimiterFilter: Parts of a token from the text get their own offsets")]
    [InlineData("Wi-Fi's", 7, "Wi 10-12|Fi 13-15|WiFi 10-15|Wi-Fi's 10-17")]
    [InlineData("a1", 2, "a 10-11|1 11-12|a1 10-12|a1 10-12")]
    [InlineData("half-stem", 12, "half 10-14|stem 15-19|halfstem 10-19|half-stem 10-22")]
    public void SourceToken_PartsKeepTheirOwnOffsets(string token, int sourceLength, string expected)
        => Assert.Equal(expected, Split(token, 10, 10 + sourceLength));

    [Theory(DisplayName = "WordDelimiterFilter: Parts of a token longer than its source get the offsets of the whole token")]
    [InlineData("dark-red wine", 3, "dark 10-13|red wine 10-13|darkred wine 10-13|dark-red wine 10-13")]
    [InlineData("x-y", 2, "x 10-12|y 10-12|xy 10-12|x-y 10-12")]
    public void LongerToken_PartsGetTheOffsetsOfTheWhole(string token, int sourceLength, string expected)
        => Assert.Equal(expected, Split(token, 10, 10 + sourceLength));

    private static string Split(string token, int startOffset, int endOffset)
    {
        var sink = new MaterialisingTokenSink();
        new WordDelimiterFilter { CatenateAll = true, PreserveOriginal = true }
            .Apply(token, startOffset, endOffset, Token.DefaultType, 1, null, sink);
        return string.Join('|', sink.Tokens.Select(static part => $"{part.Text} {part.StartOffset}-{part.EndOffset}"));
    }
}
