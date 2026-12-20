using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Scenarios;

/// <summary>Runs the default analyser over the whole corpus without indexing.</summary>
public class AnalysisScenario
{
    private const int IdentitySample = 2_000;
    private string[] texts = [];

    private static ReleaseRun Run => ReleaseRun.Current;

    [GlobalSetup]
    public void Load()
    {
        texts = [.. ReleaseCorpus.Read(Run.Request.RecordsPath).Select(static record => record.Text)];
        Run.Metrics["textBytes"] = texts.Sum(static text => (double)System.Text.Encoding.UTF8.GetByteCount(text));
    }

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public long AnalyseCorpus()
    {
        long tokens = 0;
        foreach (var text in texts)
            tokens += Run.Engine.Analyse(text);
        return tokens;
    }

    [GlobalCleanup]
    public void Identify()
    {
        Run.Metrics["tokens"] = AnalyseCorpus();
        var sample = texts.Take(IdentitySample).Select(Run.Engine.Tokens).ToArray();
        // The token text itself is large and adds nothing to the hash, so only the identity is kept.
        Run.Answers["tokenStream"] = new Protocol.ReleaseAnswers(ReleaseRun.Hash(sample), sample.Count(static tokens => tokens.Count == 0), []);
    }
}
