using System.Diagnostics.Metrics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class DiagnosticsTests
{
    private static readonly IndexFieldDefinition[] Fields = [new IndexFieldDefinition("brand", IndexFieldType.Keyword, true, true)];

    #region Slow-query log

    [Fact]
    public async Task TheSlowQueryLogKeepsTheNewestSearchesWithTheirOutcome()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields, options =>
        {
            options.SlowQueryThreshold = TimeSpan.Zero;
            options.MaximumSlowQueries = 2;
        });
        await scope.IndexAsync(("a", """{"brand":"swift"}"""));

        await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new TermQueryDefinition("brand", "swift")));
        await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new TermQueryDefinition("brand", "none")));
        Assert.False((await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new TermQueryDefinition("missing", "x")))).IsSuccess);

        SlowQueryLogResponse log = (await scope.Server.GetSlowQueriesAsync()).Value!;
        Assert.Equal(0, log.ThresholdMilliseconds);
        Assert.Equal(2, log.Entries.Count);
        SlowQueryEntry failed = log.Entries[0];
        Assert.Equal((IndexScope.IndexName, (long?)null), (failed.IndexName, failed.TotalHits));
        Assert.NotNull(failed.FailureCode);
        SlowQueryEntry empty = log.Entries[1];
        Assert.Equal((0L, (string?)null), (empty.TotalHits, empty.FailureCode));
        Assert.Contains("none", empty.Query!.Value.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSlowQueryLogCanBeTurnedOff()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields, options => options.SlowQueryThreshold = null);
        await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new MatchAllQueryDefinition()));

        SlowQueryLogResponse log = (await scope.Server.GetSlowQueriesAsync()).Value!;
        Assert.Null(log.ThresholdMilliseconds);
        Assert.Empty(log.Entries);
    }

    #endregion

    #region Analytics and metrics

    [Fact]
    public async Task AnalyticsCountSearchesThroughAliasesAndRankZeroHitQueries()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);
        await scope.IndexAsync(("a", """{"brand":"swift"}"""));
        Assert.True((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([new AliasAction(AliasActionKind.Add, "live", IndexScope.IndexName)]))).IsSuccess);

        long zeroHits = 0;
        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == "Rowles.LeanCorpus.Server" && instrument.Name == "leancorpus.server.search.zero_hits")
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref zeroHits, value));
        listener.Start();

        await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new TermQueryDefinition("brand", "swift")));
        await scope.Server.SearchAsync("live", new SearchRequest(new TermQueryDefinition("brand", "none")));
        await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new TermQueryDefinition("brand", "none")));
        await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new TermQueryDefinition("brand", "other")));
        await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new TermQueryDefinition("missing", "x")));

        SearchAnalyticsResponse analytics = (await scope.Server.GetSearchAnalyticsAsync("live")).Value!;
        Assert.Equal(IndexScope.IndexName, analytics.IndexName);
        Assert.Equal((4L, 3L, 1L), (analytics.Searches, analytics.ZeroHitSearches, analytics.FailedSearches));
        Assert.True(analytics.MaxDurationMilliseconds >= analytics.P95DurationMilliseconds && analytics.P95DurationMilliseconds >= analytics.P50DurationMilliseconds);
        Assert.Equal(2, analytics.TopZeroHitQueries.Count);
        Assert.Equal(2, analytics.TopZeroHitQueries[0].Count);
        Assert.Contains("none", analytics.TopZeroHitQueries[0].Query.GetRawText(), StringComparison.Ordinal);
        Assert.True(Interlocked.Read(ref zeroHits) >= 3);

        Assert.Equal("index_not_found", (await scope.Server.GetSearchAnalyticsAsync("missing")).Failure?.Code);
    }

    #endregion
}
