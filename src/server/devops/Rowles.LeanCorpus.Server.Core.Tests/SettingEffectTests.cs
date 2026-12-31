using System.Diagnostics.Metrics;
using System.Globalization;
using System.Reflection;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.QueryTranslation;
using Rowles.LeanCorpus.Server.Core.Schema;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

/// <summary>
/// Changes one server setting at a time and checks something it should change, at the limit and one past it.
/// <see cref="SettingCoverageTests"/> lists the settings that other tests cover.
/// </summary>
[Area(TestArea.Server)]
public sealed class SettingEffectTests
{
    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(30);

    private static readonly IndexFieldDefinition[] s_fields =
    [
        new("title", IndexFieldType.Text, Indexed: true, Stored: true),
        new("body", IndexFieldType.Text, Indexed: true, Stored: true),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    #region Queries

    [Fact]
    public async Task MaximumWildcardExpansions_LimitsPrefixQueriesToo()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumWildcardExpansions = 3);
        await scope.IndexAsync(("one", """{"title":"tea teapot teaspoon kettle ketch keep keen"}"""));

        foreach (QueryDefinition query in new QueryDefinition[] { new PrefixQueryDefinition("title", "te"), new WildcardQueryDefinition("title", "te*"), new QueryStringDefinition("te*", "title") })
            Assert.Equal(["one"], await scope.IdsAsync(query));
        foreach (QueryDefinition query in new QueryDefinition[] { new PrefixQueryDefinition("title", "ke"), new WildcardQueryDefinition("title", "ke*"), new QueryStringDefinition("ke*", "title") })
            Assert.Equal("query_too_complex", await scope.FailureAsync(query));
        Assert.Equal("query_too_complex", await scope.FailureAsync(new BooleanQueryDefinition(Must: [new PrefixQueryDefinition("title", "ke")])));
    }

    [Fact]
    public async Task MaximumWildcardPatternChars_LimitsPrefixQueriesToo()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumWildcardPatternChars = 4);
        await scope.IndexAsync(("one", """{"title":"teapot"}"""));

        Assert.Equal(["one"], await scope.IdsAsync(new PrefixQueryDefinition("title", "teap")));
        Assert.Equal("query_too_complex", await scope.FailureAsync(new PrefixQueryDefinition("title", "teapo")));
    }

    [Fact]
    public async Task MaximumPhraseTokens_LimitsStructuredPhrasesToo()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumPhraseTokens = 2);
        await scope.IndexAsync(("one", """{"title":"a pot of tea"}"""));

        Assert.Equal(["one"], await scope.IdsAsync(new PhraseQueryDefinition("title", ["pot", "tea"], Slop: 2)));
        Assert.Equal("query_too_complex", await scope.FailureAsync(new PhraseQueryDefinition("title", ["pot", "tea", "tea"], Slop: 2)));
    }

    [Fact]
    public async Task MaximumFuzzyExpansions_LimitsTheWordsAFuzzyTermMatches()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumFuzzyExpansions = 2);
        await scope.IndexAsync(("a", """{"title":"kettla"}"""), ("b", """{"title":"kettlb"}"""), ("c", """{"title":"kettlc"}"""), ("d", """{"title":"kettle"}"""));

        // The exact word is closest, then the first of the others.
        Assert.Equal(["a", "d"], await scope.IdsAsync(new FuzzyQueryDefinition("title", "kettle", 1)));
        Assert.Equal(["a", "d"], await scope.IdsAsync(new MatchQueryDefinition("title", "kettle", Fuzziness: 1)));
    }

    [Fact]
    public async Task MaximumMoreLikeThisTerms_LimitsTheTermsARequestMaySelect()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(
            [new IndexFieldDefinition("title", IndexFieldType.Text, true, true, TermVectors: true)], options => options.MaximumMoreLikeThisTerms = 3);
        await scope.IndexAsync(("one", """{"title":"teapot kettle"}"""), ("two", """{"title":"teapot"}"""));

        Assert.Equal(["two"], await scope.IdsAsync(new MoreLikeThisQueryDefinition("one", ["title"], MaxQueryTerms: 3)));
        Assert.Equal("query_too_complex", await scope.FailureAsync(new MoreLikeThisQueryDefinition("one", ["title"], MaxQueryTerms: 4)));
    }

    [Theory]
    [InlineData(nameof(ServerCoreOptions.MaximumPhraseGraphPaths), 2)]
    [InlineData(nameof(ServerCoreOptions.MaximumPhraseGraphTraversalSteps), 3)]
    [InlineData(nameof(ServerCoreOptions.MaximumCompiledPhraseTerms), 3)]
    [InlineData(nameof(ServerCoreOptions.MaximumCompiledPhraseClauses), 2)]
    public void PhraseGraphLimits_ApplyToPhrasesWithSeveralReadings(string setting, int needed)
    {
        CompiledIndexSchema schema = CompiledIndexSchema.Create(new IndexSchema(s_fields, new Dictionary<string, AnalysisDefinition>()), new IndexTopologySettings(1, 0), new MutableIndexSettings(null, null, null, null));
        // No analyser that a schema can name gives a phrase several readings.
        typeof(CompiledFieldDefinition).GetField("<Analyser>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(schema.Fields["title"], new BranchingAnalyser());

        foreach (int limit in new[] { needed, needed - 1 })
        {
            var options = new ServerCoreOptions();
            typeof(ServerCoreOptions).GetProperty(setting)!.SetValue(options, limit);
            bool translated = ServerQueryTranslator.TryTranslate(new QueryStringDefinition("\"tea pot\"", "title"), schema, options, null, null, out _, out ApiFailure? failure);
            Assert.Equal((limit == needed, limit == needed ? null : "query_too_complex"), (translated, failure?.Code));
        }
    }

    #endregion

    #region Search features

    [Fact]
    public async Task MaximumRescoreWindow_LimitsTheWindow()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumRescoreWindow = 20);
        await scope.IndexAsync(("one", """{"title":"teapot"}"""));
        SearchRequest Request(int window) => new(new MatchAllQueryDefinition(), Rescore: new RescoreDefinition(new TermQueryDefinition("title", "teapot"), window));

        Assert.Single((await scope.SearchAsync(Request(20))).Hits);
        Assert.Equal("invalid_search_request", (await scope.Server.SearchAsync(IndexScope.IndexName, Request(21), Ct)).Failure?.Code);
    }

    [Fact]
    public async Task MaximumHighlightFields_LimitsNamedFieldsAndTheDefaultChoice()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumHighlightFields = 1);
        await scope.IndexAsync(("one", """{"title":"teapot","body":"teapot"}"""));
        var query = new BooleanQueryDefinition(Should: [new TermQueryDefinition("title", "teapot"), new TermQueryDefinition("body", "teapot")]);

        SearchResponse chosen = await scope.SearchAsync(new SearchRequest(query, IncludeHighlights: true));
        Assert.Equal(["body"], chosen.Hits[0].Highlights!.Keys);
        SearchResponse named = await scope.SearchAsync(new SearchRequest(query, Highlight: new HighlightDefinition(["title"])));
        Assert.Equal(["title"], named.Hits[0].Highlights!.Keys);
        var both = new SearchRequest(query, Highlight: new HighlightDefinition(["title", "body"]));
        Assert.Equal("invalid_highlight", (await scope.Server.SearchAsync(IndexScope.IndexName, both, Ct)).Failure?.Code);
    }

    [Fact]
    public async Task MaximumSuggestionsAndMaximumAnalyseTextChars_LimitSuggestionsAndAnalysis()
    {
        await using IndexScope scope = await OpenAsync(options =>
        {
            options.MaximumSuggestions = 2;
            options.MaximumAnalyseTextChars = 6;
        });
        await scope.IndexAsync(("one", """{"title":"kettle nettle settle mettle"}"""));
        async Task<ServiceResult<SuggestResponse>> SuggestAsync(string text, int size) =>
            await scope.Server.SuggestAsync(IndexScope.IndexName, new SuggestRequest(text, "title", Size: size), Ct);

        Assert.Equal(2, Assert.Single((await SuggestAsync("pettle", 2)).Value!.Entries).Options.Count);
        Assert.Equal("invalid_suggest_request", (await SuggestAsync("pettle", 3)).Failure?.Code);
        Assert.Equal("invalid_suggest_request", (await SuggestAsync("pettles", 2)).Failure?.Code);

        Assert.Equal("kettle", Assert.Single((await scope.Server.AnalyseAsync(null, new AnalyseRequest("Kettle", Analyser: "standard"), Ct)).Value!.Tokens).Term);
        Assert.NotNull((await scope.Server.AnalyseAsync(null, new AnalyseRequest("Kettles", Analyser: "standard"), Ct)).Failure);
    }

    [Fact]
    public async Task MaximumRankEvaluationQueries_LimitsTheRatedQueries()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumRankEvaluationQueries = 2);
        await scope.IndexAsync(("one", """{"title":"teapot"}"""));
        async Task<ServiceResult<RankEvaluationResponse>> EvaluateAsync(int count) => await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest(
            [.. Enumerable.Range(0, count).Select(static i => new RatedQuery($"q{i}", new TermQueryDefinition("title", "teapot"), [new RatedDocument("one", 1)]))]), Ct);

        Assert.Equal(2, (await EvaluateAsync(2)).Value!.Details.Count);
        Assert.Equal("invalid_rank_evaluation_request", (await EvaluateAsync(3)).Failure?.Code);
    }

    [Fact]
    public async Task SearchSessionKeepAlives_SetTheLifetimeAndItsLimit()
    {
        await using IndexScope scope = await OpenAsync(options =>
        {
            options.DefaultSearchSessionKeepAlive = TimeSpan.FromMinutes(20);
            options.MaximumSearchSessionKeepAlive = TimeSpan.FromMinutes(30);
        });
        async Task<ServiceResult<SearchSessionResponse>> OpenSessionAsync(TimeSpan? keepAlive) =>
            await scope.Server.OpenSearchSessionAsync(IndexScope.IndexName, new OpenSearchSessionRequest(keepAlive), Ct);

        DateTimeOffset before = DateTimeOffset.UtcNow;
        SearchSessionResponse session = (await OpenSessionAsync(null)).Value!;
        Assert.InRange(session.ExpiresUtc, before + TimeSpan.FromMinutes(20), DateTimeOffset.UtcNow + TimeSpan.FromMinutes(20));
        Assert.True((await OpenSessionAsync(TimeSpan.FromMinutes(30))).IsSuccess);
        Assert.Equal("invalid_search_request", (await OpenSessionAsync(TimeSpan.FromMinutes(30) + TimeSpan.FromTicks(1))).Failure?.Code);
    }

    [Fact]
    public async Task MaximumScanBatchSize_LimitsScansAndReindexing()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumScanBatchSize = 2);
        Assert.True((await scope.Server.CreateAsync(new CreateIndexRequest("copy", new IndexSchema(s_fields, new Dictionary<string, AnalysisDefinition>()), new IndexTopologySettings(1, 0), new MutableIndexSettings(null, null, null, null)), Ct)).IsSuccess);

        ServiceResult<IScanCursor> opened = await scope.Server.OpenScanAsync(IndexScope.IndexName, new ScanRequest(new MatchAllQueryDefinition(), BatchSize: 2), Ct);
        Assert.True(opened.IsSuccess, opened.Failure?.Message);
        await opened.Value!.DisposeAsync();
        ServiceResult<IScanCursor> tooLarge = await scope.Server.OpenScanAsync(IndexScope.IndexName, new ScanRequest(new MatchAllQueryDefinition(), BatchSize: 3), Ct);
        // Closing the server waits for open scans, so a failing test would hang.
        await using (tooLarge.Value)
            Assert.False(tooLarge.IsSuccess);
        Assert.True((await scope.Server.StartReindexAsync(new StartReindexRequest(IndexScope.IndexName, "copy", BatchSize: 2), Ct)).IsSuccess);
        Assert.Equal("invalid_reindex_request", (await scope.Server.StartReindexAsync(new StartReindexRequest(IndexScope.IndexName, "copy", BatchSize: 3), Ct)).Failure?.Code);
    }

    #endregion

    #region Writes

    [Fact]
    public async Task MaximumUncommittedOperations_CommitsAtTheLimit()
    {
        await using IndexScope scope = await OpenAsync(options =>
        {
            options.MaximumUncommittedOperations = 3;
            options.CommitInterval = TimeSpan.FromHours(1);
        });

        // The token names a commit only when the write was committed before the answer.
        Assert.Null((await WriteAsync(scope, "one")).WriteToken!.CommitGeneration);
        Assert.Null((await WriteAsync(scope, "two")).WriteToken!.CommitGeneration);
        Assert.NotNull((await WriteAsync(scope, "three")).WriteToken!.CommitGeneration);
        Assert.Null((await WriteAsync(scope, "four")).WriteToken!.CommitGeneration);
    }

    [Fact]
    public async Task RefreshInterval_DecidesWhenARequestedCommitBecomesVisible()
    {
        await using IndexScope slow = await OpenAsync(options => (options.RefreshInterval, options.CommitInterval) = (TimeSpan.FromHours(1), TimeSpan.FromHours(1)));
        await using IndexScope quick = await OpenAsync(options => (options.RefreshInterval, options.CommitInterval) = (TimeSpan.FromMilliseconds(20), TimeSpan.FromHours(1)));
        await WriteAsync(slow, "one", RequestedWriteDurability.LocalFsync);
        await WriteAsync(quick, "one", RequestedWriteDurability.LocalFsync);

        await WaitUntilAsync(async () => (await quick.IdsAsync(new MatchAllQueryDefinition())).Length == 1);
        // This is longer than the default interval needs, and far shorter than an hour.
        await Task.Delay(1500, Ct);
        Assert.Empty(await slow.IdsAsync(new MatchAllQueryDefinition()));
    }

    [Fact]
    public async Task CommitInterval_CommitsAndMakesWritesVisible()
    {
        await using IndexScope slow = await OpenAsync(options => (options.RefreshInterval, options.CommitInterval) = (TimeSpan.FromHours(1), TimeSpan.FromHours(1)));
        await using IndexScope quick = await OpenAsync(options => (options.RefreshInterval, options.CommitInterval) = (TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(20)));
        await WriteAsync(slow, "one");
        await WriteAsync(quick, "one");

        await WaitUntilAsync(async () => (await quick.IdsAsync(new MatchAllQueryDefinition())).Length == 1);
        // This is longer than one second, and far shorter than an hour.
        await Task.Delay(1500, Ct);
        Assert.Empty(await slow.IdsAsync(new MatchAllQueryDefinition()));
    }

    [Fact]
    public async Task MaximumIdempotencyEntries_ForgetsTheOldestKey()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumIdempotencyEntries = 2);
        async Task<string?> SendAsync(string key, string id) =>
            (await scope.Server.BulkAsync(new BulkDocumentsRequest(IndexScope.IndexName, [Operation(id)], IdempotencyKey: key), Ct)).Failure?.Code;

        Assert.Null(await SendAsync("a", "1"));
        Assert.Null(await SendAsync("b", "2"));
        Assert.NotNull(await SendAsync("a", "other"));
        Assert.Null(await SendAsync("c", "3"));
        Assert.Null(await SendAsync("a", "other"));
        Assert.NotNull(await SendAsync("c", "other"));
    }

    [Theory]
    [InlineData(nameof(ServerCoreOptions.CommitInterval))]
    [InlineData(nameof(ServerCoreOptions.RefreshInterval))]
    [InlineData(nameof(ServerCoreOptions.MaximumConsistencyWait))]
    [InlineData(nameof(ServerCoreOptions.ShutdownTimeout))]
    [InlineData(nameof(ServerCoreOptions.MaximumScanDuration))]
    [InlineData(nameof(ServerCoreOptions.TelemetryInterval))]
    public void AnIntervalThatNoTimerAcceptsIsRefusedByName(string setting)
    {
        // "100" in a configuration file is a hundred days.
        foreach (string text in new[] { "100", "24.00:00:00.0000001", "0", "-00:00:01" })
        {
            var options = new ServerCoreOptions { DataRoot = "unused", TelemetryRetention = TimeSpan.FromDays(1000) };
            typeof(ServerCoreOptions).GetProperty(setting)!.SetValue(options, TimeSpan.Parse(text, CultureInfo.InvariantCulture));
            Assert.StartsWith(setting, Assert.Throws<ArgumentOutOfRangeException>(options.Validate).ParamName, StringComparison.Ordinal);
        }
        var longest = new ServerCoreOptions { DataRoot = "unused", TelemetryRetention = TimeSpan.FromDays(24) };
        if (setting != nameof(ServerCoreOptions.TelemetryInterval))
            longest.TelemetryInterval = TimeSpan.FromHours(1);
        typeof(ServerCoreOptions).GetProperty(setting)!.SetValue(longest, TimeSpan.FromDays(24));
        longest.Validate();
    }

    [Fact]
    public void ANegativeSlowQueryThresholdIsRefusedLikeOtherSettings() =>
        Assert.Equal(nameof(ServerCoreOptions.SlowQueryThreshold), Assert.Throws<ArgumentOutOfRangeException>(
            new ServerCoreOptions { DataRoot = "unused", SlowQueryThreshold = TimeSpan.FromSeconds(-1) }.Validate).ParamName);

    [Theory]
    [InlineData(nameof(ServerCoreOptions.CommitInterval))]
    [InlineData(nameof(ServerCoreOptions.RefreshInterval))]
    public async Task AnIntervalOfAnIndexThatNoTimerAcceptsIsRefused(string setting)
    {
        // "100" in a configuration file is a hundred days.
        TimeSpan tooLong = TimeSpan.Parse("100", CultureInfo.InvariantCulture);
        await using IndexScope scope = await OpenAsync(_ => { });
        MutableIndexSettings settings = setting == nameof(ServerCoreOptions.CommitInterval) ? new(null, tooLong, null, null) : new(tooLong, null, null, null);
        var created = await scope.Server.CreateAsync(new CreateIndexRequest("long", new IndexSchema(s_fields, new Dictionary<string, AnalysisDefinition>()), new IndexTopologySettings(1, 0), settings), Ct);
        Assert.False(created.IsSuccess);
        Assert.Contains("at most 24 days", created.Failure!.Message, StringComparison.Ordinal);
    }

    #endregion

    #region Operations

    [Fact]
    public async Task BackupRoot_HoldsTheBackups()
    {
        string backups = RepositoryTemporaryStorage.NewPath("server-tests", "server-backup-root-");
        try
        {
            await using IndexScope scope = await OpenAsync(options => options.BackupRoot = backups);
            await scope.IndexAsync(("one", """{"title":"teapot"}"""));
            await FinishAsync(scope, await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "nightly"), Ct));

            Assert.True(Directory.Exists(Path.Combine(backups, "nightly")));
            Assert.False(Directory.Exists(Path.Combine(scope.Root, "backups")));
            Assert.Equal("nightly", Assert.Single((await scope.Server.ListBackupsAsync(Ct)).Value!).Name);
        }
        finally
        {
            if (Directory.Exists(backups))
                Directory.Delete(backups, recursive: true);
        }
    }

    [Fact]
    public async Task MaximumQueuedOperations_LimitsWhatWaitsAcrossIndexes()
    {
        await using IndexScope scope = await OpenAsync(options =>
        {
            options.MaximumConcurrentOperations = 1;
            options.MaximumQueuedOperations = 2;
        });
        TaskCompletionSource holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var tester = new OperationContext("test", OperationKind.ManageOperations, CallerIdentity.Anonymous, DateTimeOffset.UtcNow);
        Task<OperationStatus> StartAsync(string target) => scope.Server.OperationsForTesting.StartAsync(OperationType.ForceMerge, target, ["index:" + target], tester, async (_, token) =>
        {
            holding.TrySetResult();
            await release.Task.WaitAsync(token);
            return null;
        }).AsTask();

        await StartAsync("running");
        await holding.Task.WaitAsync(s_deadline, Ct);
        await StartAsync("first");
        await StartAsync("second");
        Assert.Equal("operation_queue_full", (await scope.Server.StartForceMergeAsync(new StartForceMergeRequest(IndexScope.IndexName), Ct)).Failure?.Code);
        release.SetResult();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task MaximumConcurrentOperations_LimitsWhatRunsAtOnce(int maximum)
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumConcurrentOperations = maximum);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> CountAsync(OperationState state) => (await scope.Server.ListOperationsAsync(Ct)).Value!.Count(status => status.State == state);
        try
        {
            for (int i = 0; i < maximum + 2; i++)
                await HoldAsync(scope, "target-" + i, release.Task);
            await WaitUntilAsync(async () => await CountAsync(OperationState.Running) >= maximum);
            Assert.Equal((maximum, 2), (await CountAsync(OperationState.Running), await CountAsync(OperationState.Queued)));
        }
        finally
        {
            release.SetResult();
        }
        await WaitUntilAsync(async () => (await scope.Server.ListOperationsAsync(Ct)).Value!.All(static status => status.State == OperationState.Succeeded));
    }

    [Fact]
    public async Task ShutdownTimeout_SetsHowLongClosingWaitsForWorkThatDoesNotStop()
    {
        await using IndexScope hasty = await OpenAsync(static options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(20));
        await using IndexScope patient = await OpenAsync(static options => options.ShutdownTimeout = TimeSpan.FromHours(1));
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (IndexScope each in new[] { hasty, patient })
        {
            // An operation is running a moment before its work begins, and closing in that moment leaves nothing to wait for.
            TaskCompletionSource begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await HoldAsync(each, "target", release.Task, begun);
            await begun.Task.WaitAsync(s_deadline, Ct);
        }

        Task waiting = Task.Run(patient.Server.Dispose, Ct);
        // By default it would still be waiting.
        TimeoutException refused = await Assert.ThrowsAsync<TimeoutException>(() => Task.Run(hasty.Server.Dispose, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Contains("still stopping", refused.Message, StringComparison.Ordinal);
        Assert.False(waiting.IsCompleted);

        release.SetResult();
        await waiting.WaitAsync(s_deadline, Ct);
        // Closing may be tried again, and succeeds once the work has ended.
        await WaitUntilAsync(() =>
        {
            try
            {
                hasty.Server.Dispose();
                return Task.FromResult(true);
            }
            catch (TimeoutException)
            {
                return Task.FromResult(false);
            }
        });
    }

    [Fact]
    public async Task MaximumConsistencyWait_SetsHowLongASearchWaitsForItsWrite()
    {
        await using IndexScope hasty = await OpenAsync(static options => options.MaximumConsistencyWait = TimeSpan.FromMilliseconds(20));
        await using IndexScope patient = await OpenAsync(static options => options.MaximumConsistencyWait = TimeSpan.FromHours(1));
        foreach ((IndexScope each, string expected) in new[] { (hasty, "consistency_wait_timeout"), (patient, "consistency_wait_cancelled") })
        {
            WriteToken written = (await WriteAsync(each, "one")).WriteToken!;
            SearchRequest request = new(new MatchAllQueryDefinition(), Consistency: RequestedConsistency.ReadYourWrites, ReadToken: written with { SequenceNumber = written.SequenceNumber + 100 });
            // By default it would wait for five seconds.
            using CancellationTokenSource impatient = new(TimeSpan.FromSeconds(4));
            Assert.Equal(expected, (await each.Server.SearchAsync(IndexScope.IndexName, request, impatient.Token)).Failure?.Code);
        }
    }

    [Fact]
    public async Task MaximumRetainedOperations_DropsTheOldestFinishedOnes()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumRetainedOperations = 2);
        List<string> started = [];
        for (int i = 0; i < 4; i++)
            started.Add(await FinishAsync(scope, await scope.Server.StartForceMergeAsync(new StartForceMergeRequest(IndexScope.IndexName), Ct)));

        IReadOnlyList<OperationStatus> kept = (await scope.Server.ListOperationsAsync(Ct)).Value!;
        Assert.Equal(started.TakeLast(2).Order(StringComparer.Ordinal), kept.Select(static status => status.OperationId).Order(StringComparer.Ordinal));
    }

    #endregion

    #region Telemetry

    [Fact]
    public async Task TelemetryLimits_BoundTheHistory()
    {
        const string Meter = "Tests.SettingEffects";
        await using IndexScope scope = await OpenAsync(options =>
        {
            options.TelemetryInterval = TimeSpan.FromMinutes(1);
            options.TelemetryRetention = TimeSpan.FromMinutes(2);
            options.MaximumTelemetrySeries = 1;
            options.AdditionalTelemetryMeterNames.Add(Meter);
        });
        await using IndexScope wide = await OpenAsync(options => options.AdditionalTelemetryMeterNames.Add(Meter));
        using var meter = new Meter(Meter);
        Counter<long> counter = meter.CreateCounter<long>("sample");
        foreach (IndexScope each in new[] { scope, wide })
            Assert.True((await each.Server.SetTelemetryAsync(new SetTelemetryRequest(true), Ct)).IsSuccess);

        for (int interval = 0; interval < 4; interval++)
        {
            counter.Add(1);
            scope.Server.TelemetryForTesting.CloseIntervalForTesting();
            wide.Server.TelemetryForTesting.CloseIntervalForTesting();
        }

        async Task<TelemetrySeries[]> SeriesAsync(IndexScope each) => [.. (await each.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest(), Ct)).Value!.Series];
        TelemetryStatusResponse status = (await scope.Server.GetTelemetryStatusAsync(Ct)).Value!;
        Assert.Equal((1, 1, 60_000d, 120_000d), (status.Series, status.MaximumSeries, status.IntervalMilliseconds, status.RetentionMilliseconds));
        Assert.All(await SeriesAsync(scope), static series => Assert.InRange(series.Points.Count, 0, 2));
        Assert.Equal(4, Assert.Single(await SeriesAsync(wide), static series => series.Meter == Meter).Points.Count);
    }

    [Fact]
    public async Task MaximumTelemetryTraces_LimitsTheSpansKept()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumTelemetryTraces = 4);
        Assert.True((await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true), Ct)).IsSuccess);
        for (int i = 0; i < 20; i++)
            await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition()));

        Assert.InRange((await scope.Server.GetTelemetryTracesAsync(Ct)).Value!.Spans.Count, 1, 4);
    }

    #endregion

    #region Helpers

    private static Task<IndexScope> OpenAsync(Action<ServerCoreOptions> configure) => IndexScope.OpenAsync(s_fields, configure);

    private static BulkDocumentOperation Operation(string id) => new(DocumentOperationKind.Index, id, IndexScope.Json("""{"title":"teapot"}"""));

    private static async Task<BulkDocumentsResponse> WriteAsync(IndexScope scope, string id, RequestedWriteDurability durability = RequestedWriteDurability.Memory)
    {
        ServiceResult<BulkDocumentsResponse> written = await scope.Server.BulkAsync(new BulkDocumentsRequest(IndexScope.IndexName, [Operation(id)], Durability: durability), Ct);
        Assert.True(written.IsSuccess, written.Failure?.Message);
        return written.Value!;
    }

    private static async Task<string> FinishAsync(IndexScope scope, ServiceResult<OperationStatus> started)
    {
        Assert.True(started.IsSuccess, started.Failure?.Message);
        string id = started.Value!.OperationId;
        await WaitUntilAsync(async () => (await scope.Server.GetOperationAsync(id, Ct)).Value!.State == OperationState.Succeeded);
        return id;
    }

    /// <summary>Starts work that ignores being cancelled, and lasts until it is released.</summary>
    private static async Task<OperationStatus> HoldAsync(IndexScope scope, string target, Task release, TaskCompletionSource? begun = null)
    {
        var tester = new OperationContext("test", OperationKind.ManageOperations, CallerIdentity.Anonymous, DateTimeOffset.UtcNow);
        return await scope.Server.OperationsForTesting.StartAsync(OperationType.ForceMerge, target, ["index:" + target], tester, async (_, _) =>
        {
            begun?.TrySetResult();
            await release;
            return null;
        });
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(s_deadline);
        while (!await condition())
            await Task.Delay(10, deadline.Token);
    }

    /// <summary>Reads any text as "tea pot" and also as the one word "teapot", which takes the place of both.</summary>
    private sealed class BranchingAnalyser : IAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            sink.Add("tea", 0, 3, Token.DefaultType, 1, 1, null);
            sink.Add("teapot", 0, 7, Token.DefaultType, 0, 2, null);
            sink.Add("pot", 4, 7, Token.DefaultType, 1, 1, null);
        }
    }

    #endregion
}
