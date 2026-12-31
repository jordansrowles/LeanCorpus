using System.Diagnostics;
using System.Diagnostics.Metrics;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class TelemetryTests
{
    private static readonly IndexFieldDefinition[] Fields = [new IndexFieldDefinition("brand", IndexFieldType.Keyword, true, true)];

    /// <summary>An engine instrument the Server's commit path reports through the index's collector.</summary>
    private const string CommitDuration = "leancorpus.index.commit.duration";

    [Fact]
    public void RequestNamesAreUniqueAndExhaustive()
    {
        var names = Enum.GetValues<Abstractions.Contracts.Common.OperationKind>()
            .Select(Diagnostics.ServerActivityNames.For).ToArray();
        Assert.DoesNotContain("leancorpus.server.request.other", names);
        Assert.Distinct(names);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Rowles.*")]
    [InlineData("LeanCorpus.Server.TelemetrySession")]
    public void OptionalMetersRequireExactPublicNames(string name)
    {
        var options = new Configuration.ServerCoreOptions { DataRoot = "data" };
        options.AdditionalTelemetryMeterNames.Add(name);
        Assert.Throws<ArgumentException>(options.Validate);
    }

    [Fact]
    public async Task OptionalScopesPreserveVersionsAndPrivateReadingsStayLocal()
    {
        const string name = "Tests.OptionalMeter";
        await using IndexScope first = await IndexScope.OpenAsync(Fields, options => options.AdditionalTelemetryMeterNames.Add(name));
        await using IndexScope second = await IndexScope.OpenAsync(Fields);
        using var old = new Meter(name, "1.0");
        var before = old.CreateCounter<long>("sample");
        await first.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        await second.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        using var current = new Meter(name, "2.0");
        before.Add(1);
        current.CreateCounter<long>("sample").Add(2);
        first.Server.TelemetryForTesting.RecordSearchDuration(3, "first");
        first.Server.TelemetryForTesting.CloseIntervalForTesting();
        second.Server.TelemetryForTesting.CloseIntervalForTesting();
        var one = (await first.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest())).Value!.Series;
        var two = (await second.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest())).Value!.Series;
        Assert.Contains(one, item => item.Meter == name && item.MeterVersion == "1.0");
        Assert.Contains(one, item => item.Meter == name && item.MeterVersion == "2.0");
        Assert.Contains(one, item => item.Tags.GetValueOrDefault("index") == "first");
        Assert.DoesNotContain(two, item => item.Meter == name || item.Tags.GetValueOrDefault("index") == "first");
    }

    #region Switching

    [Fact]
    public async Task TelemetryIsOffByDefaultAndCostsTheEngineNothing()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);

        TelemetryStatusResponse status = (await scope.Server.GetTelemetryStatusAsync()).Value!;
        Assert.False(status.Enabled);
        Assert.True(status.AllowedByHost);
        Assert.Null(status.CollectingSinceUtc);
        Assert.IsType<NullMetricsCollector>(scope.Server.TelemetryForTesting.Collector.Target);

        TelemetrySeriesResponse series = (await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest())).Value!;
        Assert.False(series.Enabled);
        Assert.Empty(series.Series);
        Assert.False((await scope.Server.GetTelemetryTracesAsync()).Value!.Enabled);
        Assert.False(File.Exists(Path.Combine(scope.Root, TelemetryStateStore.FileName)));
    }

    [Fact]
    public async Task SwitchingOnCollectsFromAnIndexOpenedBeforeWithoutReopeningIt()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);
        await scope.IndexAsync(("a", """{"brand":"swift"}"""));
        object handle = scope.Server.GetHandleForTesting(IndexScope.IndexName)!;

        TelemetryStatusResponse enabled = (await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true))).Value!;
        Assert.True(enabled.Enabled);
        Assert.NotNull(enabled.CollectingSinceUtc);
        Assert.IsType<MeterMetricsCollector>(scope.Server.TelemetryForTesting.Collector.Target);

        await scope.SearchAsync(new SearchRequest(new TermQueryDefinition("brand", "swift")));
        await scope.IndexAsync(("b", """{"brand":"swift"}"""));
        Assert.True((await scope.Server.CommitAsync(IndexScope.IndexName)).IsSuccess);
        scope.Server.TelemetryForTesting.CloseIntervalForTesting();

        Assert.Same(handle, scope.Server.GetHandleForTesting(IndexScope.IndexName));
        TelemetrySeriesResponse series = (await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest())).Value!;
        Assert.True(series.Enabled);
        // The engine reading comes through the collector the index received when it opened, before the switch.
        TelemetrySeries engine = Assert.Single(series.Series, item => item.Instrument == CommitDuration);
        Assert.Equal(TelemetryInstrumentKind.Histogram, engine.Kind);
        Assert.Equal("5.0.0", engine.MeterVersion);
        Assert.Contains(series.Series, item => item.Instrument == "leancorpus.server.search.duration"
            && item.MeterVersion == "1.0.0-preview.1" && !item.Tags.ContainsKey("index"));
        Assert.True(engine.Points.Sum(point => point.Count) >= 1);
        TelemetrySeries searches = Assert.Single(series.Series, item => item.Instrument == "leancorpus.server.search.duration_by_index" && item.Tags.GetValueOrDefault("index") == IndexScope.IndexName);
        TelemetryPoint point = Assert.Single(searches.Points);
        Assert.True(point.Count >= 1);
        Assert.True(point.Minimum <= point.P50 && point.P50 <= point.P99 && point.P99 <= point.Maximum);
        Assert.Contains(series.Series, item => item.Instrument == "leancorpus.server.requests" && item.Tags.GetValueOrDefault("operation") == "Search");

        TelemetrySeriesResponse filtered = (await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest("leancorpus.server.search"))).Value!;
        Assert.All(filtered.Series, item => Assert.StartsWith("leancorpus.server.search", item.Instrument, StringComparison.Ordinal));
        Assert.Empty((await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest(null, DateTimeOffset.UtcNow.AddHours(1)))).Value!.Series);
    }

    [Fact]
    public async Task SwitchingOffStopsCollectionAndDiscardsTheHistory()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);
        await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        await scope.IndexAsync(("a", """{"brand":"swift"}"""));
        await scope.Server.CommitAsync(IndexScope.IndexName);
        scope.Server.TelemetryForTesting.CloseIntervalForTesting();
        Assert.Contains((await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest(CommitDuration))).Value!.Series, item => item.Points.Count > 0);

        TelemetryStatusResponse disabled = (await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(false))).Value!;
        Assert.False(disabled.Enabled);
        Assert.Equal(0, disabled.Series);
        Assert.IsType<NullMetricsCollector>(scope.Server.TelemetryForTesting.Collector.Target);
        await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition()));
        Assert.Empty((await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest())).Value!.Series);

        // Switching on again starts an empty history: nothing from the earlier collection returns.
        await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        scope.Server.TelemetryForTesting.CloseIntervalForTesting();
        Assert.DoesNotContain((await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest(CommitDuration))).Value!.Series, item => item.Points.Count > 0);
    }

    [Fact]
    public async Task TheSwitchSurvivesARestart()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-telemetry-");
        try
        {
            await using (IndexScope first = await IndexScope.OpenAsync(Fields, root: root, deleteRoot: false))
                Assert.True((await first.Server.SetTelemetryAsync(new SetTelemetryRequest(true))).IsSuccess);
            Assert.True(File.Exists(Path.Combine(root, TelemetryStateStore.FileName)));

            await using (IndexScope second = await IndexScope.AttachAsync(root))
            {
                Assert.True((await second.Server.GetTelemetryStatusAsync()).Value!.Enabled);
                Assert.IsType<MeterMetricsCollector>(second.Server.TelemetryForTesting.Collector.Target);
                Assert.True((await second.Server.SetTelemetryAsync(new SetTelemetryRequest(false))).IsSuccess);
            }

            await using (IndexScope third = await IndexScope.AttachAsync(root))
                Assert.False((await third.Server.GetTelemetryStatusAsync()).Value!.Enabled);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"formatVersion":99,"enabled":true}""")]
    public async Task AnUnreadableSwitchFileStartsTheServerWithTelemetryOff(string contents)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-telemetry-");
        try
        {
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, TelemetryStateStore.FileName);
            await File.WriteAllTextAsync(path, contents);

            await using IndexScope scope = await IndexScope.OpenAsync(Fields, root: root, deleteRoot: false);
            TelemetryStatusResponse status = (await scope.Server.GetTelemetryStatusAsync()).Value!;
            Assert.False(status.Enabled);
            Assert.Contains(TelemetryStateStore.FileName, status.StateWarning, StringComparison.Ordinal);
            Assert.Equal(status.StateWarning, scope.Server.TelemetryStateWarning);

            // The next switch records a valid file and clears the warning.
            TelemetryStatusResponse enabled = (await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true))).Value!;
            Assert.True(enabled.Enabled);
            Assert.Null(enabled.StateWarning);
            Assert.Null(scope.Server.TelemetryStateWarning);
            Assert.Equal((true, (string?)null), await new TelemetryStateStore(root).LoadAsync(CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TheHostCanForbidCollectionEvenWhenItWasRecordedOn()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-telemetry-");
        try
        {
            await using (IndexScope first = await IndexScope.OpenAsync(Fields, root: root, deleteRoot: false))
                await first.Server.SetTelemetryAsync(new SetTelemetryRequest(true));

            await using (IndexScope scope = await IndexScope.OpenAsync(Fields, options => options.AllowTelemetry = false, root: Path.Combine(root, "forbidden"), deleteRoot: false))
            {
                Assert.Equal("telemetry_not_allowed", (await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true))).Failure?.Code);
                TelemetryStatusResponse status = (await scope.Server.GetTelemetryStatusAsync()).Value!;
                Assert.False(status.Enabled);
                Assert.False(status.AllowedByHost);
                Assert.True((await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(false))).IsSuccess);
            }

            // Recorded on by an earlier run, but the host now forbids it: collection stays off.
            File.Copy(Path.Combine(root, TelemetryStateStore.FileName), Path.Combine(root, "forbidden", TelemetryStateStore.FileName), overwrite: true);
            await using IndexScope reopened = await IndexScope.AttachAsync(Path.Combine(root, "forbidden"), options => options.AllowTelemetry = false);
            Assert.False((await reopened.Server.GetTelemetryStatusAsync()).Value!.Enabled);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ACollectorConfiguredByTheHostKeepsReceivingReadings()
    {
        CountingCollector host = new();
        await using IndexScope scope = await IndexScope.OpenAsync(Fields, options =>
            options.EngineProfile = LeanCorpusConfigurationProfile.Create(defaults => defaults.Diagnostics.MetricsCollectorFactory = () => host));

        await scope.IndexAsync(("a", """{"brand":"swift"}"""));
        await scope.Server.CommitAsync(IndexScope.IndexName);
        int whileOff = host.Commits;
        Assert.True(whileOff >= 1);

        await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        await scope.IndexAsync(("b", """{"brand":"swift"}"""));
        await scope.Server.CommitAsync(IndexScope.IndexName);
        scope.Server.TelemetryForTesting.CloseIntervalForTesting();
        Assert.True(host.Commits > whileOff);
        Assert.Contains((await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest(CommitDuration))).Value!.Series, item => item.Points.Count > 0);
    }

    [Fact]
    public async Task AHostMeterCollectorAndServerTelemetryEachCountAnEngineReadingOnce()
    {
        // The host exports engine metrics the usual way: a meter collector in the engine profile, read by a listener.
        CountingCollector host = new(new MeterMetricsCollector());
        long exported = 0;
        using MeterListener exporter = new()
        {
            InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == ServerTelemetry.EngineMeterName && instrument.Name == CommitDuration)
                    listener.EnableMeasurementEvents(instrument);
            },
        };
        exporter.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref exported));
        exporter.Start();
        await using IndexScope scope = await IndexScope.OpenAsync(Fields, options =>
            options.EngineProfile = LeanCorpusConfigurationProfile.Create(defaults => defaults.Diagnostics.MetricsCollectorFactory = () => host));
        await scope.IndexAsync(("a", """{"brand":"swift"}"""));

        await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        int commitsBefore = host.Commits;
        long exportedBefore = Interlocked.Read(ref exported);
        await scope.IndexAsync(("b", """{"brand":"swift"}"""));
        Assert.True((await scope.Server.CommitAsync(IndexScope.IndexName)).IsSuccess);
        scope.Server.TelemetryForTesting.CloseIntervalForTesting();

        int commits = host.Commits - commitsBefore;
        Assert.True(commits >= 1);
        Assert.Equal(commits, Interlocked.Read(ref exported) - exportedBefore);
        TelemetrySeries series = Assert.Single((await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest(CommitDuration))).Value!.Series);
        Assert.Equal(ServerTelemetry.EngineMeterName, series.Meter);
        Assert.Equal(commits, series.Points.Sum(point => point.Count));
    }

    [Fact]
    public async Task SwitchingRepeatedlyDuringSearchesAndWritesIsSafe()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);
        using CancellationTokenSource stop = new();
        Task load = Task.Run(async () =>
        {
            int written = 0;
            while (!stop.IsCancellationRequested)
            {
                await scope.IndexAsync(($"d{written++}", """{"brand":"swift"}"""));
                await scope.SearchAsync(new SearchRequest(new TermQueryDefinition("brand", "swift")));
            }
        });

        Task[] toggles = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                Assert.True((await scope.Server.SetTelemetryAsync(new SetTelemetryRequest((i + worker) % 2 == 0))).IsSuccess);
                scope.Server.TelemetryForTesting.CloseIntervalForTesting();
                await scope.Server.GetTelemetrySeriesAsync(new TelemetrySeriesRequest());
            }
        })).ToArray();
        await Task.WhenAll(toggles);
        await stop.CancelAsync();
        await load;

        TelemetryStatusResponse status = (await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(false))).Value!;
        Assert.False(status.Enabled);
        Assert.IsType<NullMetricsCollector>(scope.Server.TelemetryForTesting.Collector.Target);
    }

    [Fact]
    public async Task SwitchingAfterShutdownIsRefused()
    {
        IndexScope scope = await IndexScope.OpenAsync(Fields);
        await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        await scope.DisposeAsync();

        Assert.Equal("server_stopping", (await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(false))).Failure?.Code);
        Assert.IsType<NullMetricsCollector>(scope.Server.TelemetryForTesting.Collector.Target);
    }

    #endregion

    #region Traces

    [Fact]
    public async Task RecentTracesSummariseRequestsWithoutQueryText()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);
        await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        await scope.SearchAsync(new SearchRequest(new TermQueryDefinition("brand", "secret-term")));
        Assert.False((await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new TermQueryDefinition("missing", "x")))).IsSuccess);

        // Spans are collected process-wide, so other servers in this test run may add their own; look for ours.
        TelemetryTracesResponse traces = (await scope.Server.GetTelemetryTracesAsync()).Value!;
        Assert.True(traces.Enabled);
        TelemetrySpan[] searches = traces.Spans.Where(span => span.Source == "Rowles.LeanCorpus.Server" && span.Name == "leancorpus.server.request.search" && span.SourceVersion == "1.0.0-preview.1" && span.IndexName == IndexScope.IndexName).ToArray();
        Assert.Contains(searches, span => span.Status == "ok" && span.ErrorType is null);
        Assert.Contains(searches, span => span.Status == "error" && span.ErrorType is { Length: > 0 });
        Assert.DoesNotContain(traces.Spans, span => string.Join('|', span.Name, span.IndexName, span.ErrorType, span.Status).Contains("secret-term", StringComparison.Ordinal));
        Assert.True((await scope.Server.GetTelemetryStatusAsync()).Value!.Traces >= 2);
    }

    [Fact]
    public async Task EngineSpansAreChildrenOfTheRequestSpan()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);
        await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        // Spans are collected process-wide and other tests use the same index name, so this test's request runs under
        // its own root span and is found through it.
        using ActivitySource source = new("Rowles.LeanCorpus.Tests.Telemetry.Parenting");
        using ActivityListener listener = new()
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        string rootId;
        using (Activity root = source.StartActivity("test-root")!)
        {
            rootId = root.SpanId.ToHexString();
            // The bulk request refreshes, so the engine commits inside it.
            await scope.IndexAsync(("a", """{"brand":"swift"}"""));
        }

        IReadOnlyList<TelemetrySpan> spans = (await scope.Server.GetTelemetryTracesAsync()).Value!.Spans;
        TelemetrySpan request = Assert.Single(spans, span => span.Source == "Rowles.LeanCorpus.Server" && span.ParentSpanId == rootId);
        TelemetrySpan commit = Assert.Single(spans, span => span.Name == "leancorpus.index.commit" && span.ParentSpanId == request.SpanId);
        Assert.Equal(request.SpanId, commit.ParentSpanId);
        // The engine does not know the index name; the summary takes it from the request span.
        Assert.Equal(IndexScope.IndexName, commit.IndexName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StorageSpansAreKeptOnlyWhenTheHostAsksForThem(bool storageSpans)
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields, options => options.TelemetryStorageSpans = storageSpans);
        await scope.Server.SetTelemetryAsync(new SetTelemetryRequest(true));
        await scope.IndexAsync(("a", """{"brand":"swift"}"""));
        await scope.SearchAsync(new SearchRequest(new TermQueryDefinition("brand", "swift")));

        IReadOnlyList<TelemetrySpan> spans = (await scope.Server.GetTelemetryTracesAsync()).Value!.Spans;
        Assert.Contains(spans, span => span.Source == ServerTelemetry.ServerSourceName);
        Assert.Equal(storageSpans, spans.Any(span => span.Source == ServerTelemetry.StorageSourceName));
    }

    [Fact]
    public void ABusySourceCannotPushAnotherSourcesSpansOut()
    {
        using ActivitySource busy = new("Rowles.LeanCorpus.Tests.Telemetry.Busy");
        using ActivitySource quiet = new("Rowles.LeanCorpus.Tests.Telemetry.Quiet");
        using ActivityListener listener = new()
        {
            ShouldListenTo = candidate => candidate == busy || candidate == quiet,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        TelemetryTraceBuffer buffer = new(4, [quiet.Name, busy.Name]);

        using (Activity request = quiet.StartActivity("request")!)
        {
            request.SetTag(TelemetryTraceBuffer.IndexTag, "products");
            request.Stop();
            buffer.Add(request);
        }
        for (int i = 0; i < 50; i++)
        {
            using Activity chatter = busy.StartActivity($"chatter-{i}")!;
            chatter.Stop();
            buffer.Add(chatter);
        }
        using (Activity unlisted = new Activity("other"))
        {
            unlisted.Start().Stop();
            buffer.Add(unlisted);
        }

        IReadOnlyList<TelemetrySpan> spans = buffer.Read();
        Assert.Equal(3, buffer.Count);
        Assert.Equal(["chatter-49", "chatter-48", "request"], spans.Select(span => span.Name));
        Assert.Single(spans, span => span.Name == "request" && span.IndexName == "products");
        Assert.DoesNotContain(spans, span => span.Name == "other");
    }

    [Fact]
    public void ATraceSummaryKeepsOnlyItsFixedFields()
    {
        using ActivitySource source = new("Rowles.LeanCorpus.Tests.Telemetry");
        using ActivityListener listener = new()
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        TelemetryTraceBuffer buffer = new(2);

        for (int i = 0; i < 3; i++)
        {
            using Activity activity = source.StartActivity($"span-{i}")!;
            activity.SetTag("index", "products");
            activity.SetTag("query", "secret");
            activity.SetTag("error.type", 42);
            activity.Stop();
            buffer.Add(activity);
        }

        Assert.Equal(2, buffer.Count);
        IReadOnlyList<TelemetrySpan> spans = buffer.Read();
        Assert.Equal(["span-2", "span-1"], spans.Select(span => span.Name));
        Assert.All(spans, span => Assert.Equal(("products", (string?)null, "unset"), (span.IndexName, span.ErrorType, span.Status)));
        Assert.Equal(
            ["DurationMilliseconds", "ErrorType", "IndexName", "Name", "ParentSpanId", "Source", "SourceVersion", "SpanId", "StartUtc", "Status", "TraceId"],
            typeof(TelemetrySpan).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    #endregion

    #region History

    [Fact]
    public void TheSeriesLimitCountsDroppedReadings()
    {
        using Meter meter = new("Rowles.LeanCorpus.Tests.Telemetry.Limit");
        Counter<long> counter = meter.CreateCounter<long>("requests");
        TelemetryHistory history = new(maximumSeries: 2, intervals: 3);
        TelemetryInstrument instrument = TelemetryInstrument.From(counter);

        history.Record(instrument, 1, [new("index", "a")]);
        history.Record(instrument, 2, [new("index", "b")]);
        history.Record(instrument, 3, [new("index", "c")]);
        history.Record(instrument, 4, [new("index", "a")]);
        history.Close(DateTimeOffset.UnixEpoch);

        Assert.Equal((2, 1L), (history.SeriesCount, history.DroppedReadings));
        IReadOnlyList<TelemetrySeries> series = history.Read(null, null);
        Assert.Equal([5d, 2d], series.Select(item => item.Points.Single().Value));
    }

    [Fact]
    public void TagsOutsideTheKeptSetNeverReachTheHistoryAndBusyInstrumentsShareOneOtherSeries()
    {
        using Meter meter = new("Rowles.LeanCorpus.Tests.Telemetry.Tags");
        Counter<long> counter = meter.CreateCounter<long>("requests");
        TelemetryHistory history = new(maximumSeries: 1_000, intervals: 3);
        TelemetryInstrument instrument = TelemetryInstrument.From(counter);

        for (int i = 0; i < TelemetryHistory.MaximumSeriesPerInstrument + 10; i++)
            history.Record(instrument, 1, [new("index", $"i{i}"), new("query", "secret")]);
        history.Close(DateTimeOffset.UnixEpoch);

        IReadOnlyList<TelemetrySeries> series = history.Read(null, null);
        Assert.Equal(TelemetryHistory.MaximumSeriesPerInstrument + 1, series.Count);
        Assert.All(series, item => Assert.Equal(["index"], item.Tags.Keys));
        TelemetrySeries other = Assert.Single(series, item => item.Tags["index"] == TelemetryHistory.OtherValue);
        Assert.Equal(10, other.Points.Single().Value);
    }

    [Fact]
    public void HistoryKeepsTheConfiguredNumberOfIntervalsAndAggregatesEachKind()
    {
        using Meter meter = new("Rowles.LeanCorpus.Tests.Telemetry.Kinds");
        TelemetryHistory history = new(maximumSeries: 10, intervals: 2);
        TelemetryInstrument distribution = TelemetryInstrument.From(meter.CreateHistogram<double>("latency", "ms"));
        TelemetryInstrument total = TelemetryInstrument.From(meter.CreateUpDownCounter<long>("pending"));
        TelemetryInstrument sum = TelemetryInstrument.From(meter.CreateCounter<long>("count"));

        for (int interval = 0; interval < 3; interval++)
        {
            for (int value = 1; value <= 100; value++)
                history.Record(distribution, value, []);
            history.Record(total, interval == 2 ? -1 : 2, []);
            if (interval != 1)
                history.Record(sum, 7, []);
            history.Close(DateTimeOffset.UnixEpoch.AddSeconds(interval * 10));
        }

        IReadOnlyList<TelemetrySeries> series = history.Read(null, null);
        TelemetrySeries latency = Assert.Single(series, item => item.Instrument == "latency");
        Assert.Equal([10d, 20d], latency.Points.Select(point => (point.StartUtc - DateTimeOffset.UnixEpoch).TotalSeconds));
        TelemetryPoint last = latency.Points[^1];
        Assert.Equal((100L, 5050d, 1d, 100d), (last.Count, last.Value, last.Minimum!.Value, last.Maximum!.Value));
        Assert.InRange(last.P50!.Value, 50 / 1.2, 50 * 1.2);
        Assert.InRange(last.P99!.Value, 99 / 1.2, 100);
        Assert.Equal([4d, 3d], Assert.Single(series, item => item.Instrument == "pending").Points.Select(point => point.Value));
        Assert.Equal(TelemetryInstrumentKind.Gauge, Assert.Single(series, item => item.Instrument == "pending").Kind);
        // A counter with no reading in an interval has no point for it.
        Assert.Equal([20d], Assert.Single(series, item => item.Instrument == "count").Points.Select(point => (point.StartUtc - DateTimeOffset.UnixEpoch).TotalSeconds));
    }

    #endregion

    private sealed class CountingCollector(IMetricsCollector? inner = null) : IMetricsCollector
    {
        private int _commits;

        internal int Commits => Volatile.Read(ref _commits);

        public void RecordSearchLatency(TimeSpan elapsed) { }

        public void RecordCacheHit() { }

        public void RecordCacheMiss() { }

        public void RecordFlush(TimeSpan elapsed) { }

        public void RecordMerge(TimeSpan elapsed, int segmentsMerged) { }

        public void RecordCommit(TimeSpan elapsed)
        {
            inner?.RecordCommit(elapsed);
            Interlocked.Increment(ref _commits);
        }

        public MetricsSnapshot GetSnapshot() => MetricsSnapshot.Empty;
    }
}
