using System.Reflection;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Engines;

internal static class EngineFactory
{
    public static IReleaseEngine Create(string name) => name == "rowles-text" ? new RowlesTextEngine()
        : throw new InvalidDataException($"Unknown release benchmark engine '{name}'.");
}

/// <summary>The standalone package's default English pipeline. It has no index, so only analysis can run.</summary>
internal sealed class RowlesTextEngine : IReleaseEngine
{
    private readonly IAnalyser analyser = AnalyserFactory.Create("en");
    private readonly CountingSink counter = new();

    public string InformationalVersion =>
        typeof(IAnalyser).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public bool SupportsForceMerge => false;

    public IReleaseWriter OpenWriter(string path) => throw NoIndex();

    public IReleaseReader OpenReader(string path) => throw NoIndex();

    public int CountSegments(string path) => throw NoIndex();

    public long Analyse(string text)
    {
        counter.Count = 0;
        analyser.Analyse(text, counter);
        return counter.Count;
    }

    public IReadOnlyList<string> Tokens(string text)
    {
        var sink = new TextSink();
        analyser.Analyse(text, sink);
        return sink.Tokens;
    }

    private static NotSupportedException NoIndex() => new("Rowles.Text provides analysis only.");

    private sealed class CountingSink : ISpanTokenSink
    {
        public long Count;

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, byte[]? payload) => Count++;
    }

    private sealed class TextSink : ISpanTokenSink
    {
        public List<string> Tokens { get; } = [];

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, byte[]? payload) =>
            Tokens.Add(text.ToString());
    }
}
