namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>Whether the server is collecting telemetry, and how much it keeps.</summary>
/// <param name="Enabled">Whether collection is on.</param>
/// <param name="AllowedByHost">Whether the host allows collection; when <see langword="false"/>, it cannot be switched on.</param>
/// <param name="CollectingSinceUtc">When the current collection started, or <see langword="null"/> when collection is off.</param>
/// <param name="IntervalMilliseconds">The width of one aggregation interval.</param>
/// <param name="RetentionMilliseconds">How much history is kept.</param>
/// <param name="Series">The number of distinct series collected.</param>
/// <param name="MaximumSeries">The most series kept; readings for further series are dropped.</param>
/// <param name="DroppedReadings">Readings that were not kept because the series limit was reached.</param>
/// <param name="Traces">The number of recent span summaries kept.</param>
/// <param name="MemoryBudgetBytes">The memory reserved for history while collection is on.</param>
/// <param name="StateWarning">
/// Why the switch recorded by an earlier run was ignored at start, for example an unreadable <c>telemetry.json</c>;
/// <see langword="null"/> otherwise. Collection then started off, and the next switch clears it.
/// </param>
public sealed record TelemetryStatusResponse(
    bool Enabled,
    bool AllowedByHost,
    DateTimeOffset? CollectingSinceUtc,
    double IntervalMilliseconds,
    double RetentionMilliseconds,
    int Series,
    int MaximumSeries,
    long DroppedReadings,
    int Traces,
    long MemoryBudgetBytes,
    string? StateWarning = null);
