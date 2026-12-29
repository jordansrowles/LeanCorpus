namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>Built-in collectors expose vector graph fallbacks, wasted traversal work and refused builds (ADR052).</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Diagnostics)]
public sealed class VectorGraphMetricsTests
{
    [Theory(DisplayName = "Metrics: Collectors Count Wasted Traversals, Predicted Fallbacks And Skipped Builds")]
    [InlineData(false)]
    [InlineData(true)]
    public void Collectors_CountWastedTraversalsPredictedFallbacksAndSkippedBuilds(bool meter)
    {
        using var disposable = meter ? new MeterMetricsCollector() : null;
        IMetricsCollector metrics = disposable ?? (IMetricsCollector)new DefaultMetricsCollector();

        // What a listener of this meter sees: the names of the routes and of the reasons.
        var tags = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, self) =>
        {
            if (instrument.Meter.Name.StartsWith("Rowles.LeanCorpus", StringComparison.Ordinal))
                self.EnableMeasurementEvents(instrument);
        };
        int thread = Environment.CurrentManagedThreadId;
        listener.SetMeasurementEventCallback<long>((_, _, pairs, _) =>
        {
            foreach (var pair in pairs)
            {
                if (Environment.CurrentManagedThreadId == thread && pair.Key is "route" or "reason")
                    tags.Add($"{pair.Value}");
            }
        });
        listener.Start();

        metrics.RecordVectorSearchRoute(VectorSearchRoute.Graph);
        metrics.RecordVectorSearchRoute(VectorSearchRoute.ExactBudgetPredicted);
        metrics.RecordVectorSearchRoute(VectorSearchRoute.ExactBudgetExceeded);
        metrics.RecordVectorGraphWastedTraversal(TimeSpan.FromMilliseconds(2), 1_500);
        metrics.RecordVectorGraphWastedTraversal(TimeSpan.FromMilliseconds(1), 500);
        metrics.RecordVectorGraphBuildSkipped(VectorGraphBuildSkipReason.Unreachable);
        metrics.RecordVectorGraphBuildSkipped(VectorGraphBuildSkipReason.TooLarge);

        var snapshot = metrics.GetSnapshot();
        Assert.Equal(1, snapshot.VectorGraphRouteCount);
        Assert.Equal(2, snapshot.VectorGraphFallbackCount);
        Assert.Equal(2, snapshot.VectorGraphWastedTraversalCount);
        Assert.Equal(2_000, snapshot.VectorGraphWastedEvaluations);
        Assert.Equal(3.0, snapshot.VectorGraphWastedTotalMs, 3);
        Assert.Equal(2, snapshot.VectorGraphBuildSkippedCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => metrics.RecordVectorGraphWastedTraversal(TimeSpan.Zero, -1));
        Assert.Equal(meter ? ["graph", "exact_budget_predicted", "exact_budget_exceeded", "unreachable", "too_large"] : [], tags);
    }
}
