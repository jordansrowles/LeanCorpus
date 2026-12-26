using System.Diagnostics;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Tokenisers;

namespace Rowles.Text.Tests;

[Category(TestCategory.Unit)]
[Area(TestArea.Tokenisers)]
public sealed class MediaWikiTokeniserTests
{
    private static readonly Dictionary<string, string> TypeNames = new()
    {
        [MediaWikiTokeniser.CategoryType] = "category",
        [MediaWikiTokeniser.InternalLinkType] = "link",
        [MediaWikiTokeniser.ExternalLinkType] = "external",
        [MediaWikiTokeniser.HeadingType] = "heading",
        [MediaWikiTokeniser.BoldType] = "bold",
        [MediaWikiTokeniser.ItalicType] = "italic",
        [MediaWikiTokeniser.CitationType] = "citation",
    };

    [Theory(DisplayName = "MediaWiki tokeniser: Each piece of markup gives its words and their type")]
    // Plain text keeps its words whole, whatever quotes, brackets and signs are in it.
    [InlineData("The Severn doesn't end at Shepperdine", "The Severn doesn't end at Shepperdine")]
    [InlineData("see https://example.org/map?q=Wye&z=3 today", "see https://example.org/map?q=Wye&z=3:url today")]
    [InlineData("a = b < c [d] 'e'", "a b c d e")]
    [InlineData("", "")]
    // Headings
    [InlineData("== River Wye ==", "River:heading Wye:heading")]
    [InlineData("=Wye=", "Wye")]
    [InlineData("Source\n===Mouth===\nChepstow", "Source Mouth:heading Chepstow")]
    [InlineData("======Deep======\r\nWye", "Deep:heading Wye")]
    [InlineData("== Wye == trailing\nSevern", "Wye:heading Severn")]
    [InlineData("not == a heading ==", "not a heading")]
    [InlineData("== open\nclosed ==", "open closed")]
    [InlineData("== Rivers\n== Lakes ==", "Rivers Lakes:heading")]
    [InlineData("====", "")]
    // Bold and italic
    [InlineData("''Wye'' '''Usk''' '''''Tawe''''' Neath", "Wye:italic Usk:bold Tawe:bold Neath")]
    [InlineData("the '''Tywi'''s mouth", "the Tywi:bold s mouth")]
    [InlineData("'''bold ''both''' italic'' plain", "bold:bold both:bold italic plain")]
    [InlineData("''italic '''both''' more'' plain", "italic:italic both:italic more:italic plain")]
    [InlineData("'''bold ''both''''' plain", "bold:bold both:bold plain")]
    [InlineData("''italic '''both''''' plain", "italic:italic both:italic plain")]
    [InlineData("'''''both''' italic'' plain", "both:bold italic:bold plain")]
    [InlineData("'''''both'' bold''' plain", "both:bold bold:bold plain")]
    [InlineData("''''quoted'''' plain", "quoted:bold plain")]
    [InlineData("''''''''Wye''''' plain", "Wye:bold plain")]
    [InlineData("''open\nnext'' line", "open next line")]
    [InlineData("'''open ''italic'' text", "open italic:italic text")]
    [InlineData("'''''open ''text", "open text")]
    [InlineData("Wye''", "Wye")]
    // Categories: the part after the bar only sorts the page.
    [InlineData("[[Category:Rivers of Wales]]", "Rivers:category of:category Wales:category")]
    [InlineData("[[category:Rivers|Wye]] Usk", "Rivers:category Usk")]
    [InlineData("[[:Category:Rivers]]", "Category:link Rivers:link")]
    [InlineData("[[Category:]]", "")]
    // Links
    [InlineData("[[Hay-on-Wye]]s", "Hay-on-Wye:link s")]
    [InlineData("[[Hay-on-Wye|the town]]", "the:link town:link")]
    [InlineData("[[File:Wye.jpg|thumb|A bridge]]", "A:link bridge:link")]
    [InlineData("[[]] [[|]] [[open", "open")]
    [InlineData("[[open [[Wye]] and [[Usk", "open:link Wye:link and Usk")]
    [InlineData("[https://example.org/ The map] Wye", "https://example.org/:external The:external map:external Wye")]
    [InlineData("[https://example.org/a]", "https://example.org/a:external")]
    [InlineData("[https://example.org/a, the map]", "https://example.org/a:external the:external map:external")]
    [InlineData("[https://example.org/ open\nWye]", "https://example.org/:url open Wye")]
    [InlineData("[Wye]", "Wye")]
    [InlineData("Wye [", "Wye")]
    // Citations
    [InlineData("Wye<ref>Ordnance Survey</ref> Usk", "Wye Ordnance:citation Survey:citation Usk")]
    [InlineData("Wye<ref name=\"os\" group=a>Survey</ref> <REF name='os' />Usk", "Wye Survey:citation Usk")]
    [InlineData("<ref/>Wye<ref></ref>", "Wye")]
    [InlineData("<references /> Wye", "references Wye")]
    [InlineData("<ref>open", "ref open")]
    [InlineData("<ref", "ref")]
    public void Markup_GivesWordsAndTypes(string text, string expected)
        => Assert.Equal(expected, string.Join(' ', Tokenise(text).Select(static token => token.Type switch
        {
            Token.DefaultType => token.Text,
            UrlEmailTokeniser.UrlType => $"{token.Text}:url",
            _ => $"{token.Text}:{TypeNames[token.Type]}",
        })));

    [Fact(DisplayName = "MediaWiki tokeniser: Random markup keeps every plain word and its place")]
    public void RandomMarkup_KeepsWordsAndOffsets()
    {
        string[] pieces = ["'", "''", "'''", "'''''", "[", "[[", "]", "]]", "|", "=", "==", "\n", " ", "<", "<ref", "<ref>", "</ref>", ">", "/", "Category:", "https://example.org/", " wye ", " usk ", " tawe "];
        var random = new Random(17); // NOSONAR: S2245, repeatable test data.
        for (int round = 0; round < 20_000; round++)
        {
            string text = string.Concat(Enumerable.Range(0, random.Next(1, 14)).Select(_ => pieces[random.Next(pieces.Length)]));
            int end = 0;
            foreach (var token in Tokenise(text))
            {
                Assert.True(token.StartOffset >= end, $"'{token.Text}' overlaps the word before it in: {text}");
                Assert.Equal(token.Text, text[token.StartOffset..token.EndOffset]);
                end = token.EndOffset;
            }
        }
    }

    [Theory(DisplayName = "MediaWiki tokeniser: Markup without an end is not searched again for each opening")]
    [InlineData("[")]
    [InlineData("[[a ")]
    [InlineData("[www.a ")]
    [InlineData("<ref>")]
    [InlineData("<ref ")]
    [InlineData("''a'''b")]
    [InlineData("'a ")]
    [InlineData("\n==a")]
    public void ManyOpenings_TakeLittleTime(string opening)
    {
        string text = string.Concat(Enumerable.Repeat(opening, 3_000_000 / opening.Length));
        var watch = Stopwatch.StartNew();
        new MediaWikiTokeniser().Tokenise(text, new CountingSink());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"It took {watch.Elapsed}.");
    }

    private static IReadOnlyList<Token> Tokenise(string text)
    {
        var sink = new MaterialisingTokenSink();
        new MediaWikiTokeniser().Tokenise(text, sink);
        return sink.Tokens;
    }

    private sealed class CountingSink : ISpanTokenSink
    {
        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type = Token.DefaultType, int positionIncrement = 1, byte[]? payload = null)
        {
        }
    }
}
