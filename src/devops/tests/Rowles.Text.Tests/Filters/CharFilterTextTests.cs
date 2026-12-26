using System.Diagnostics;
using Rowles.LeanCorpus.Analysis.Filters;

namespace Rowles.Text.Tests.Filters;

/// <summary>The text that character filters give.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public sealed class CharFilterTextTests
{
    [Theory(DisplayName = "HTML strip: only markup is taken out")]
    [InlineData("<p>Hello <b>York</b></p>", " Hello  York  ")]
    [InlineData("a < b and more text", "a < b and more text")]
    [InlineData("a <b and more text", "a <b and more text")]
    [InlineData("5<6 and 7>6", "5<6 and 7>6")]
    [InlineData("I <3 York <br/> tea", "I <3 York   tea")]
    [InlineData("one<!-- a > b <i>x</i> -->two", "one two")]
    [InlineData("one<!-- never closed <b>two", "one two")]
    [InlineData("<a title=\"a > b\">link</a>", " link ")]
    [InlineData("<a title='a > b' href = \"x\">link</a>", " link ")]
    [InlineData("<p don't>one</p> isn't", " one  isn't")]
    [InlineData("<a title=\"never closed>link</a> end", " link  end")]
    [InlineData("<?xml version=\"1.0\"?><!DOCTYPE html>x", "  x")]
    [InlineData("caf&eacute; caf&#233; caf&#xE9; caf&#XE9;", "caf\u00e9 caf\u00e9 caf\u00e9 caf\u00e9")]
    [InlineData("fish &amp; chips &lt;b&gt;", "fish & chips <b>")]
    [InlineData("&#128512;!", "\U0001F600!")]
    [InlineData("a&nbsp;b", "a\u00a0b")]
    [InlineData("a&nosuchname;b&#0;c&#7;d&#99999999;e", "a b c d e")]
    [InlineData("fish & chips; R&D &; &#;", "fish & chips; R&D &; &#;")]
    public void HtmlStrip_TakesOnlyMarkupOut(string source, string expected)
        => Assert.Equal(expected, new HtmlStripCharFilter().Filter(source).Text);

    [Theory(DisplayName = "HTML strip: hostile text takes no more than linear time")]
    [InlineData("<a =\">\"")]
    [InlineData("<a =\"")]
    [InlineData("<a ='>")]
    [InlineData("<!--")]
    [InlineData("<a ")]
    [InlineData("&a")]
    public void HtmlStrip_IsLinear(string piece)
    {
        string text = string.Concat(Enumerable.Repeat(piece, 100_000)) + ">";
        var watch = Stopwatch.StartNew();
        new HtmlStripCharFilter().Filter(text);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
    }

    [Fact(DisplayName = "Mapping: the longest match is replaced, once, whatever the order of the mappings")]
    public void Mapping_IsDoneOnce()
    {
        KeyValuePair<string, string>[] mappings =
            [new("a", "b"), new("b", "a"), new("ph", "f"), new("pho", "PHO"), new("f", "x"), new("\u201c", "\""), new("gone", ""), new("one", "1")];
        foreach (var order in (KeyValuePair<string, string>[][])[mappings, [.. mappings.Reverse()]])
        {
            var filter = new MappingCharFilter(new Dictionary<string, string>(order));
            Assert.Equal("ba", filter.Filter("ab").Text);
            Assert.Equal("fbse PHOne x", filter.Filter("phase phone f").Text);
            Assert.Equal("\"1  g", filter.Filter("\u201cone gone g").Text);
            Assert.Equal("nothing to do", filter.Filter("nothing to do").Text);
            Assert.Equal("", filter.Filter("").Text);
        }
    }

    [Fact(DisplayName = "Mapping: later changes to the dictionary do not matter, and empty strings cannot be mapped")]
    public void Mapping_KeepsItsOwnMappings()
    {
        var mappings = new Dictionary<string, string> { ["a"] = "b" };
        var filter = new MappingCharFilter(mappings);
        mappings["a"] = "c";
        Assert.Equal("b", filter.Filter("a").Text);
        Assert.Equal("a", new MappingCharFilter(new Dictionary<string, string>()).Filter("a").Text);
        Assert.Throws<ArgumentException>(() => new MappingCharFilter(new Dictionary<string, string> { [""] = "b" }));
    }
}
