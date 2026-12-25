namespace Rowles.LeanCorpus.Server.AdminUI.Features.Tools;

/// <summary>One row of a latency table: a tag value with its reading count and latest percentiles.</summary>
/// <param name="Name">The tag value, such as an operation or index name.</param>
/// <param name="Count">Readings across the retained history.</param>
/// <param name="P50">Median of the latest interval, in milliseconds.</param>
/// <param name="P95">95th percentile of the latest interval, in milliseconds.</param>
/// <param name="P99">99th percentile of the latest interval, in milliseconds.</param>
/// <param name="Trend">The 95th percentile of each retained interval, oldest first.</param>
public sealed record LatencyRow(string Name, long Count, double? P50, double? P95, double? P99, IReadOnlyList<double> Trend);
