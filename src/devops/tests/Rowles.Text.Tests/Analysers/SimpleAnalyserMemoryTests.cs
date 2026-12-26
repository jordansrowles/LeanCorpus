using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.Text.Tests;

/// <summary>The analysers without filters pass their tokens on, and keep none of the text.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public sealed class SimpleAnalyserMemoryTests
{
    public static TheoryData<string> Analysers => ["keyword", "simple", "whitespace"];

    [Theory(DisplayName = "Simple analysers: new texts take no memory")]
    [MemberData(nameof(Analysers))]
    public void Analyse_NewTexts_AllocatesNothing(string name)
    {
        IAnalyser analyser = Create(name);
        var sink = new LastTokenSink();
        string[] texts = [.. Enumerable.Range(0, 200).Select(static i => $"Whitby harbour {(char)('a' + i % 26)}{(char)('a' + i / 26)}")];
        analyser.Analyse(texts[0], sink);

        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (string text in texts)
            analyser.Analyse(text, sink);

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory(DisplayName = "Simple analysers: a long word comes out whole")]
    [MemberData(nameof(Analysers))]
    public void Analyse_LongWord(string name)
    {
        string word = string.Concat(Enumerable.Repeat("Leeds", 2_000));
        var sink = new LastTokenSink();
        IAnalyser analyser = Create(name);

        analyser.Analyse(word, sink);
        Assert.Equal(name == "simple" ? word.ToLowerInvariant() : word, new string(sink.Text));
        analyser.Analyse("York", sink);
        Assert.Equal(name == "simple" ? "york" : "York", new string(sink.Text));
    }

    private static IAnalyser Create(string name) => name switch
    {
        "keyword" => new KeywordAnalyser(),
        "simple" => new SimpleAnalyser(),
        _ => new WhitespaceAnalyser(),
    };

    private sealed class LastTokenSink : ISpanTokenSink
    {
        private readonly char[] _text = new char[20_000];
        private int _length;

        internal ReadOnlySpan<char> Text => _text.AsSpan(0, _length);

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type = Token.DefaultType,
            int positionIncrement = 1, byte[]? payload = null)
        {
            text.CopyTo(_text);
            _length = text.Length;
        }
    }
}
