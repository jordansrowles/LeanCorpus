using System.Diagnostics;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;
using Rowles.LeanCorpus.ReleaseBenchmarks.Engines;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Scenarios;

/// <summary>Searches the shared index as ingest left it, so each version's own segment layout is included.</summary>
public abstract class SearchScenario
{
    protected const int FamilySize = ReleaseQueries.FamilySize;

    protected static ReleaseRun Run => ReleaseRun.Current;

    protected static ReleaseQueries Queries => Run.Queries;

    protected IReleaseReader Reader { get; private set; } = null!;

    [GlobalSetup]
    public void Open() => Reader = Run.Engine.OpenReader(Run.SharedIndex);

    [GlobalCleanup]
    public void Close() => Reader.Dispose();

    protected static int RunFamily<T>(IReadOnlyList<T> family, Func<T, int> search)
    {
        var hits = 0;
        for (var index = 0; index < family.Count; index++)
            hits += search(family[index]);
        return hits;
    }
}

public class TermScenario : SearchScenario
{
    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int HighTerm() => RunFamily(Queries.HighTerms, Reader.Term);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int MedTerm() => RunFamily(Queries.MedTerms, Reader.Term);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int LowTerm() => RunFamily(Queries.LowTerms, Reader.Term);
}

public class BooleanScenario : SearchScenario
{
    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int AndHighHigh() => RunFamily(Queries.HighHighPairs, Reader.And);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int AndHighMed() => RunFamily(Queries.HighMedPairs, Reader.And);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int AndHighLow() => RunFamily(Queries.HighLowPairs, Reader.And);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int OrHighHigh() => RunFamily(Queries.HighHighPairs, Reader.Or);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int OrHighMed() => RunFamily(Queries.HighMedPairs, Reader.Or);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int OrHighLow() => RunFamily(Queries.HighLowPairs, Reader.Or);
}

public class PhraseScenario : SearchScenario
{
    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int TwoWordPhrase() => RunFamily(Queries.TwoWordPhrases, Reader.Phrase);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int ThreeWordPhrase() => RunFamily(Queries.ThreeWordPhrases, Reader.Phrase);
}

public class MultiTermScenario : SearchScenario
{
    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int Prefix() => RunFamily(Queries.Prefixes, Reader.Prefix);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int Wildcard() => RunFamily(Queries.Wildcards, Reader.Wildcard);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int Fuzzy() => RunFamily(Queries.Misspellings, Reader.Fuzzy);
}

public class SortAndRangeScenario : SearchScenario
{
    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int RangeOnePercent() => RunFamily(Queries.OnePercentWindows, Reader.Range);

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int HighTermInTenPercentRange()
    {
        var hits = 0;
        for (var index = 0; index < FamilySize; index++)
            hits += Reader.TermInRange(Queries.HighTerms[index], Queries.TenPercentWindows[index]);
        return hits;
    }

    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int HighTermSortedByTimestamp() => RunFamily(Queries.HighTerms, Reader.TermSortedByTimestamp);
}

public class HighlightScenario : SearchScenario
{
    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int SearchFetchAndHighlight() => RunFamily(Queries.HighMedPairs, Reader.Highlight);
}

public class LookupScenario : SearchScenario
{
    [Benchmark(OperationsPerInvoke = FamilySize), MethodImpl(MethodImplOptions.NoInlining)]
    public int PrimaryKeyLookup() => RunFamily(Queries.DocumentIds, id => Reader.Lookup(id) is null ? 0 : 1);
}

/// <summary>Opens the index and answers one query after its pages were dropped from the page cache.</summary>
public class OpenScenario
{
    private static ReleaseRun Run => ReleaseRun.Current;

    /// <summary>Runs before BenchmarkDotNet starts, so it also pays this process's first JIT and type loading.</summary>
    public static void MeasureColdProcess()
    {
        Run.Metrics["pageCacheEvicted"] = ProcessMemory.EvictFromPageCache(Run.SharedIndex) ? 1 : 0;
        var term = Run.Queries.HighTerms[0];
        var timer = Stopwatch.StartNew();
        using var reader = Run.Engine.OpenReader(Run.SharedIndex);
        var opened = timer.Elapsed;
        reader.Term(term);
        Run.Metrics["coldProcessOpenNanoseconds"] = opened.TotalNanoseconds;
        Run.Metrics["coldProcessFirstResultNanoseconds"] = timer.Elapsed.TotalNanoseconds;
    }

    [IterationSetup]
    public void Evict() => ProcessMemory.EvictFromPageCache(Run.SharedIndex);

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public int OpenAndFirstQuery()
    {
        using var reader = Run.Engine.OpenReader(Run.SharedIndex);
        return reader.Term(Run.Queries.HighTerms[0]);
    }
}
