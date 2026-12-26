using Rowles.DataForge.Workloads;

namespace Rowles.DataForge.Tests.Workloads;

public sealed class WikipediaEligibilityTests
{
    private static readonly DateTimeOffset Timestamp = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Accepts_exact_eligible_shape_and_counts_whitespace_tokens()
    {
        var text = string.Concat(Enumerable.Repeat("wordtoken ", 50));
        var result = WikipediaEligibility.Evaluate(0, 17, false, 99, Timestamp, text);

        Assert.True(result.IsEligible);
        Assert.Equal(50, result.TokenCount);
        Assert.Equal(text.TrimEnd(), result.Text);
        // Lines end words as spaces do, and several together count once.
        var lines = string.Concat(Enumerable.Repeat("word token\n\n", 25));
        Assert.Equal(50, WikipediaEligibility.Evaluate(0, 17, false, 99, Timestamp, lines).TokenCount);
        Assert.Equal((WikipediaEligibilityRejection.TooFewTokens, 39), Words(39));
        Assert.Equal((WikipediaEligibilityRejection.None, 40), Words(40));

        static (WikipediaEligibilityRejection, int) Words(int count)
        {
            var words = WikipediaEligibility.Evaluate(0, 17, false, 99, Timestamp, string.Join('\t', Enumerable.Repeat("wordtoken", count)));
            return (words.Rejection, words.TokenCount);
        }
    }

    [Theory]
    [InlineData(1, 0, true, 0, null, null, WikipediaEligibilityRejection.NonMainNamespace)]
    [InlineData(-1, 1, false, 1, 0, "text", WikipediaEligibilityRejection.NonMainNamespace)]
    [InlineData(0, 0, true, 1, 0, "text", WikipediaEligibilityRejection.MissingRevision)]
    [InlineData(0, 1, true, 0, null, null, WikipediaEligibilityRejection.Redirect)]
    [InlineData(0, 1, false, 0, 0, "text", WikipediaEligibilityRejection.MissingRevision)]
    [InlineData(0, 1, false, 1, null, "text", WikipediaEligibilityRejection.MissingRevision)]
    [InlineData(0, 1, false, 1, 60, "text", WikipediaEligibilityRejection.MissingRevision)]
    [InlineData(0, 1, false, 1, 0, null, WikipediaEligibilityRejection.MissingText)]
    [InlineData(0, 1, false, 1, 0, "text", WikipediaEligibilityRejection.RawTooSmall)]
    public void Returns_stable_rejection_reasons(int namespaceId, ulong pageId, bool redirect, ulong revisionId, int? offsetMinutes, string? text,
        WikipediaEligibilityRejection expected)
    {
        DateTimeOffset? timestamp = offsetMinutes is int minutes ? Timestamp.ToOffset(TimeSpan.FromMinutes(minutes)) : null;
        var result = WikipediaEligibility.Evaluate(namespaceId, pageId, redirect, revisionId, timestamp, text);
        Assert.Equal(expected, result.Rejection);
        Assert.False(result.IsEligible);
        Assert.Null(result.Text);
    }

    [Fact]
    public void Enforces_raw_and_normalised_size_and_token_limits()
    {
        Assert.Equal(WikipediaEligibilityRejection.RawTooSmall,
            WikipediaEligibility.Evaluate(0, 1, false, 1, Timestamp, new string('x', 255)).Rejection);
        Assert.Equal(WikipediaEligibilityRejection.TooFewTokens,
            WikipediaEligibility.Evaluate(0, 1, false, 1, Timestamp, new string('x', 300)).Rejection);
        Assert.Equal(WikipediaEligibilityRejection.RawTooLarge,
            WikipediaEligibility.Evaluate(0, 1, false, 1, Timestamp, new string('a', 4 * 1024 * 1024 + 1)).Rejection);
        const int mebibyte = 1024 * 1024;
        Assert.Equal(WikipediaEligibilityRejection.NormalisedTooSmall, Evaluate(new string('x', 255) + "<br/>"));
        Assert.Equal(WikipediaEligibilityRejection.TooFewTokens, Evaluate(new string('a', 2 * mebibyte)));
        // The normaliser has the same limit and refuses the text first.
        Assert.Equal(WikipediaEligibilityRejection.NormalisationFailed, Evaluate(new string('a', 2 * mebibyte + 1)));
        Assert.Equal(WikipediaEligibilityRejection.NormalisationFailed, Evaluate(new string('a', 4 * mebibyte)));
        // The limits count bytes.
        Assert.Equal(WikipediaEligibilityRejection.TooFewTokens, Evaluate(new string('é', 128)));
        Assert.Equal(WikipediaEligibilityRejection.RawTooLarge, Evaluate(new string('é', 2 * mebibyte + 1)));

        static WikipediaEligibilityRejection Evaluate(string text) => WikipediaEligibility.Evaluate(0, 1, false, 1, Timestamp, text).Rejection;
    }

    [Fact]
    public void Rejects_unpaired_surrogates_as_normalisation_failure()
    {
        // Not in a string literal: BenchmarkDotNet rewrites this assembly and half a pair does not survive that.
        char high = (char)0xd83d, low = (char)0xde00;
        string words = string.Concat(Enumerable.Repeat("wordtoken ", 50));
        foreach (string broken in new[] { new string(high, 200), words + high, low + words, $"{words}{low}{high}{words}" })
        {
            Assert.Contains(broken, char.IsSurrogate);
            Assert.Equal(WikipediaEligibilityRejection.NormalisationFailed, WikipediaEligibility.Evaluate(0, 1, false, 1, Timestamp, broken).Rejection);
        }
        Assert.True(WikipediaEligibility.Evaluate(0, 1, false, 1, Timestamp, $"{words}{high}{low}").IsEligible);
    }
}
