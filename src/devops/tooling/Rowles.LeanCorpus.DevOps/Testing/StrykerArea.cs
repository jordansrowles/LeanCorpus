namespace Rowles.LeanCorpus.DevOps.Testing;

/// <summary>A part of the product that one Stryker run can mutate, with the tests that judge it.</summary>
/// <param name="Name">The name given to <c>--area</c>.</param>
/// <param name="TestProject">The test project folder, from the repository root.</param>
/// <param name="Project">The mutated project file name.</param>
/// <param name="Source">The mutated project's folder, from the repository root.</param>
/// <param name="TestFilter">The tests to run.</param>
internal sealed record StrykerArea(string Name, string TestProject, string Project, string Source, string TestFilter)
{
    private const string CoreTests = "src/devops/tests/Rowles.LeanCorpus.Tests.Core";
    private const string CoreSource = "src/core/Rowles.LeanCorpus";
    private const string OtherName = "Other";

    /// <summary>
    /// Tests too slow for Stryker, which allows 30 seconds to find what a test covers. A slower test counts as covering
    /// everything, so it would run again for every change. Stryker's build is many times slower than a normal one, so
    /// some of these usually take under a second. Its log names each test that times out. An entry is a class, or one
    /// of its methods.
    /// </summary>
    internal static IReadOnlyList<string> SlowCoreTests { get; } =
    [
        "BackgroundFileCheckTests.ChangedBit_Anywhere_IsFound",
        "LazySegmentReaderTests.Constructor_ManyMinimalSegments_LoadsNoHeavyReaderStates",
        "MetadataClassificationTests.Test_namespace_primary_area_and_category_match_its_metadata",
        "SegmentMergerTests.ForceMerge_KeepsTermsMatchingMoreThan4096Blocks",
        "BkdSearchBench.NumericRange_Versus_LinearScan",
        "MergeConcurrencyTests.Cascade_DoesNotDeadlockWithFrequentCommits",
        "DwptTests.DwptPool_ConcurrentProducersOverBudget_DoNotFlushNearEmptySegments",
        "PhysicalIndexRuntimeProcessTests.SeparateProcessCannotOpenTheWriterUntilTerminalClose",
        "ConcurrentIndexingTests.ConcurrentReadersDuringWriterCommits_NeverThrowAndEventuallySeeCommittedDocs",
        "LevenshteinConstructionTests.MatchesReferenceByteDistance",
        "StoredFieldsBoundaryIntegrationTests.MaximumRawDocumentWithExpandingCodecRoundTrips",
        "VectorGraphRobustnessTests.Numerics_MixedMagnitudesRankByCosineWithRecall",
        "VectorGraphRobustnessTests.Reachability_AdversarialTopologiesStayFullyReachable",
        "VectorGraphTests.Build_EveryStructuralInvariantHolds",
        "VectorGraphTests.Build_LevelDistributionFollowsOneOverM",
        "VectorGraphTests.Build_SameSeedAndInputs_ProduceIdenticalGraph",
        "VectorGraphTests.Search_Budget_StopsTraversalAndReportsIt",
        "VectorGraphTests.Search_ClusteredData_ReachesRecallWithBoundedVisits",
        "VectorGraphTests.Search_Eligibility_RestrictsResultsButNotRouting",
        "AllocationProfileTest",
        "AllocationRegressionTests",
        "BooleanUncheckedCursorTests.Boolean_EvictedSegmentStates_AreNotUsedAfterRelease",
        "BooleanUncheckedCursorTests.Boolean_NeverMatchingShould_ChangesNothing",
        "BooleanUncheckedCursorTests.Boolean_QueriesStayCorrect_DuringConcurrentRefresh",
        "BooleanUncheckedCursorTests.Boolean_ResultsAndScores_InvariantAcrossSegmentCount",
        "CombinedFieldsQueryPinTests.CombinedFields_QueriesStayCorrect_DuringConcurrentRefresh",
        "CommitSearcherRaceReproTests.CommitWithSearcherManagerLoop_NoFileNotFoundException",
        "CommitSearcherRaceReproTests.CommitWithSearcherManagerStressLoop_NoCrash",
        "ConcurrentIndexingTests.AddDocumentsConcurrent_ProducesContiguousDocIds_AndStoredFieldsMatchPostings",
        "ConcurrentIndexingTests.ConcurrentProducers_SingleDwptWithUniqueFieldsRemainSearchable",
        "FlushProfileTest.FlushProfile_MeasureAddVsCommit",
        "FuzzyExpansionCachePolicyTests.NoHitWorkingSetsFollowBoundedGenerationPolicy",
        "FuzzySearcherCacheIntegrationTests.CachedAndBypassedExpansionsKeepTermsAndDistancesForUnicodeAcrossSegments",
        "IndexCodecMigratorTests.Migrate_Reframe_UsesBoundedManagedMemory",
        "LargeScaleStressTests.Index20KDocs_AllSearchable",
        "MergeCorrectnessTests.BackgroundMerge_DoesNotResurrectDeleteCommittedDuringMerge",
        "MergeMemoryTests.Merge_OfLargeSegments_AllocatesFarLessThanTotalDocBytes",
        "MergeMemoryTests.Merge_WideSparsePayloadColumns_StaysWithinAllocationBudgetAndPreservesValues",
        "NumericAggregatorPostHocTests.EmptyAndSparseHits_AllocateLittleScratch",
        "NumericAggregatorPostHocTests.InterleavedHits_MatchStreamingCollector",
        "PerfSmokeTests.TermQuery_PerfSmoke_MeasuresLatencyAndAllocations",
        "PhraseQueryScaleTest.BackpressureFlush_DoesNotDeadlock",
        "PhraseQueryScaleTest.PhraseQuery_TwoAndThreeWords_LargeCorpus_ReturnsTheExactDocuments",
        "ReaderCacheAccountingTests.ReaderCache_ConcurrentLeases_LoseNoRefresh",
        "ReaderCacheAccountingTests.ReaderCache_MappedFilesOverByteLimit_AreNotEvicted",
        "SegmentMergerTests.Merge_StreamsHighDimensionFloat32VectorsWithinBoundedAllocation",
        "SegmentReaderDocValuesColumnTests.NumericDocValuesFallback_ReadsOneDocumentWithoutExpandingTheColumn",
        "SortedNumericResolutionTests.AllocationDoesNotGrowWithCandidateCount",
        "SortedSearchResourceControlTests.LargeSortedQueries_RetainOnlyTopN_ForSingleMultiAndSpatialPaths",
        "SpatialSharedDecodingTests.SpatialAggregations_CombinedRequest_MatchesEachAlone",
        "VectorAllocationScalingTests.UnfilteredQueryAllocation_DoesNotGrowWithDocumentCount",
        "VectorExactScanSpanTests.FlatScan_DoesNotAllocatePerVector",
        "VectorGraphEndToEndTests",
        "WorkbenchCommandsTests.Compact_MergesCopiedIndexAndPreservesSource"
    ];

    /// <inheritdoc cref="SlowCoreTests"/>
    internal static IReadOnlyList<string> SlowTextTests { get; } =
    [
        "SnowballPortContractTests.DifferentialFuzz_ProductionMatchesReference",
        "AnalyserFactoryControlsTests.DefaultPipelineOutput_MatchesItsRecordedFingerprint"
    ];

    /// <summary>Core areas named after a source folder. <c>Other</c> takes everything outside them.</summary>
    internal static IReadOnlyList<StrykerArea> All { get; } =
    [
        // Chaos tests are left out unless asked for: they are slow, and random input makes a verdict change between runs.
        Core("Store", "(Area=Store|Area=CodecKit)&Category!=Chaos"),
        Core("Index", "(Area=Index|Area=Store)&Category!=Chaos"),
        Core("Codecs", "(Area=CodecKit|Area=Index)&Category!=Chaos"),
        Core("Search", "Area=Search&Category!=Chaos"),
        Core(OtherName, "Area!=Store&Area!=Index&Area!=CodecKit&Area!=Search&Category!=Chaos"),
        new("Text", "src/devops/tests/Rowles.Text.Tests", "Rowles.Text.csproj", "src/core/Rowles.Text", Except(SlowTextTests))
    ];

    private const string WithoutChaos = "&Category!=Chaos";

    /// <summary>
    /// The same area with its chaos tests, or null when it has none to add. Store also takes the Index tests,
    /// because the crash and power loss tests that judge its file code are there.
    /// </summary>
    internal StrykerArea? WithChaos() => TestFilter.Contains(WithoutChaos, StringComparison.Ordinal)
        ? this with { TestFilter = TestFilter.Replace(WithoutChaos, "", StringComparison.Ordinal).Replace("(Area=Store|", "(Area=Index|Area=Store|", StringComparison.Ordinal) }
        : null;

    internal static IEnumerable<string> Names => All.Select(static area => area.Name);

    internal static StrykerArea? Find(string name) =>
        All.FirstOrDefault(area => area.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Lists the files to mutate, relative to <see cref="Source"/>, without generated code or build output.</summary>
    internal IReadOnlyList<string> Files(string root)
    {
        string source = Path.Combine(root, Source);
        return [.. Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(source, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(static path => !path.Split('/').Any(static part => part is "bin" or "obj" or "Generated"))
            .Where(Owns)
            .Order(StringComparer.Ordinal)];
    }

    private static StrykerArea Core(string name, string filter) =>
        new(name, CoreTests, "Rowles.LeanCorpus.csproj", CoreSource, $"{filter}&{Except(SlowCoreTests)}");

    private static string Except(IEnumerable<string> tests) =>
        string.Join('&', tests.Select(static test => "FullyQualifiedName!~" + test));

    private bool Owns(string path)
    {
        if (Source != CoreSource)
            return true;
        string folder = path.Split('/')[0];
        return Name == OtherName
            ? !All.Any(area => area.Source == CoreSource && area.Name == folder)
            : folder == Name;
    }
}
