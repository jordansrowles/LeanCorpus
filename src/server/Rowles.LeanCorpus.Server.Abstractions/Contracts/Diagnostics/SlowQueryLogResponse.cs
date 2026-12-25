namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>The most recent slow searches, newest first, kept in memory since the server started.</summary>
/// <param name="ThresholdMilliseconds">The slow-query threshold, or <see langword="null"/> when the log is off.</param>
/// <param name="Entries">The retained entries.</param>
public sealed record SlowQueryLogResponse(double? ThresholdMilliseconds, IReadOnlyList<SlowQueryEntry> Entries);
