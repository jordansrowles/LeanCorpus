using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;
using Rowles.LeanCorpus.ReleaseBenchmarks.Engines;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Scenarios;

public enum MeasurementPlan
{
    /// <summary>Short operations: BenchmarkDotNet's own warm-up, pilot and iteration control.</summary>
    Throughput,

    /// <summary>One operation is a whole index build, rewrite or corpus pass: no warm-up and three iterations.</summary>
    WholeIndex,

    /// <summary>One operation per iteration with setup before each, after one warm-up.</summary>
    ColdOpen,

    /// <summary>The scenario measures itself.</summary>
    Custom
}

public sealed record ScenarioDefinition(
    string Id,
    MeasurementPlan Plan,
    Type? BenchmarkType,
    bool NeedsQueries,
    bool NeedsSharedIndex,
    Func<IReleaseEngine, bool>? IsSupported = null,
    Action? BeforeBenchmarks = null,
    Action<ReleaseRun>? CollectAnswers = null);

public static class ScenarioCatalog
{
    /// <summary>In execution order. Single-producer ingest builds the index every later scenario reads.</summary>
    public static IReadOnlyList<ScenarioDefinition> All { get; } =
    [
        new("ingest", MeasurementPlan.WholeIndex, typeof(IngestScenario), NeedsQueries: false, NeedsSharedIndex: false),
        new("ingest-concurrent", MeasurementPlan.WholeIndex, typeof(ConcurrentIngestScenario), NeedsQueries: false, NeedsSharedIndex: false),
        new("force-merge", MeasurementPlan.WholeIndex, typeof(ForceMergeScenario), NeedsQueries: false, NeedsSharedIndex: true,
            IsSupported: static engine => engine.SupportsForceMerge),
        new("open", MeasurementPlan.ColdOpen, typeof(OpenScenario), NeedsQueries: true, NeedsSharedIndex: true,
            BeforeBenchmarks: OpenScenario.MeasureColdProcess),
        new("term", MeasurementPlan.Throughput, typeof(TermScenario), NeedsQueries: true, NeedsSharedIndex: true,
            CollectAnswers: static run => Collect(run, (reader, queries) =>
            [
                ("HighTerm", Each(reader, queries.HighTerms, reader.Term)),
                ("MedTerm", Each(reader, queries.MedTerms, reader.Term)),
                ("LowTerm", Each(reader, queries.LowTerms, reader.Term))
            ])),
        new("boolean", MeasurementPlan.Throughput, typeof(BooleanScenario), NeedsQueries: true, NeedsSharedIndex: true,
            CollectAnswers: static run => Collect(run, (reader, queries) =>
            [
                ("AndHighHigh", Each(reader, queries.HighHighPairs, reader.And)),
                ("AndHighMed", Each(reader, queries.HighMedPairs, reader.And)),
                ("AndHighLow", Each(reader, queries.HighLowPairs, reader.And)),
                ("OrHighHigh", Each(reader, queries.HighHighPairs, reader.Or)),
                ("OrHighMed", Each(reader, queries.HighMedPairs, reader.Or)),
                ("OrHighLow", Each(reader, queries.HighLowPairs, reader.Or))
            ])),
        new("phrase", MeasurementPlan.Throughput, typeof(PhraseScenario), NeedsQueries: true, NeedsSharedIndex: true,
            CollectAnswers: static run => Collect(run, (reader, queries) =>
            [
                ("TwoWordPhrase", Each(reader, queries.TwoWordPhrases, reader.Phrase)),
                ("ThreeWordPhrase", Each(reader, queries.ThreeWordPhrases, reader.Phrase))
            ])),
        new("multi-term", MeasurementPlan.Throughput, typeof(MultiTermScenario), NeedsQueries: true, NeedsSharedIndex: true,
            CollectAnswers: static run => Collect(run, (reader, queries) =>
            [
                ("Prefix", Each(reader, queries.Prefixes, reader.Prefix)),
                ("Wildcard", Each(reader, queries.Wildcards, reader.Wildcard)),
                ("Fuzzy", Each(reader, queries.Misspellings, reader.Fuzzy))
            ])),
        new("sort-and-range", MeasurementPlan.Throughput, typeof(SortAndRangeScenario), NeedsQueries: true, NeedsSharedIndex: true,
            CollectAnswers: static run => Collect(run, (reader, queries) =>
            [
                ("RangeOnePercent", Each(reader, queries.OnePercentWindows, reader.Range)),
                ("HighTermInTenPercentRange", Each(reader, [.. Enumerable.Range(0, ReleaseQueries.FamilySize)],
                    index => reader.TermInRange(queries.HighTerms[index], queries.TenPercentWindows[index]))),
                ("HighTermSortedByTimestamp", Each(reader, queries.HighTerms, reader.TermSortedByTimestamp))
            ])),
        new("highlight", MeasurementPlan.Throughput, typeof(HighlightScenario), NeedsQueries: true, NeedsSharedIndex: true,
            CollectAnswers: static run => Collect(run, (reader, queries) =>
                [("SearchFetchAndHighlight", Each(reader, queries.HighMedPairs, reader.Highlight))])),
        new("lookup", MeasurementPlan.Throughput, typeof(LookupScenario), NeedsQueries: true, NeedsSharedIndex: true,
            CollectAnswers: static run => Collect(run, (reader, queries) =>
                [("PrimaryKeyLookup", Each(reader, queries.DocumentIds, id => reader.Lookup(id) is null ? 0 : 1))])),
        new("update-churn", MeasurementPlan.WholeIndex, typeof(UpdateChurnScenario), NeedsQueries: false, NeedsSharedIndex: true),
        new("mixed", MeasurementPlan.Custom, BenchmarkType: null, NeedsQueries: true, NeedsSharedIndex: true,
            BeforeBenchmarks: MixedScenario.Measure),
        new("analysis", MeasurementPlan.WholeIndex, typeof(AnalysisScenario), NeedsQueries: false, NeedsSharedIndex: false)
    ];

    public static ScenarioDefinition Get(string id) =>
        All.FirstOrDefault(scenario => scenario.Id == id) ?? throw new ArgumentException($"Unknown release scenario '{id}'.", nameof(id));

    private static void Collect(ReleaseRun run, Func<IReleaseReader, ReleaseQueries, IReadOnlyList<(string Name, IReadOnlyList<IReadOnlyList<string>> Results)>> collect)
    {
        using var reader = run.Engine.OpenReader(run.SharedIndex);
        foreach (var (name, results) in collect(reader, run.Queries))
            run.RecordAnswers(name, results);
    }

    private static IReadOnlyList<IReadOnlyList<string>> Each<T>(IReleaseReader reader, IReadOnlyList<T> family, Func<T, int> search) =>
        [.. family.Select(query =>
        {
            search(query);
            return reader.LastHitIds();
        })];
}
