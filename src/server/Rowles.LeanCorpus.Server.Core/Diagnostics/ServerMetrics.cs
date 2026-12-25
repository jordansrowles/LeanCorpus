using System.Diagnostics.Metrics;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics;

/// <summary>The Server's meter and the instruments shared across its components.</summary>
internal static class ServerMetrics
{
    internal static readonly Meter Meter = new(ServerTelemetryIdentity.MeterName, ServerTelemetryIdentity.Version);

    internal static readonly Counter<long> SearchFailures = Meter.CreateCounter<long>("leancorpus.server.search.failures", "{query}", description: "Searches that failed after admission, tagged by failure code.");

    internal static readonly Counter<long> ZeroHitSearches = Meter.CreateCounter<long>("leancorpus.server.search.zero_hits", "{query}", description: "Completed searches that matched nothing.");

    internal static readonly Counter<long> SlowSearches = Meter.CreateCounter<long>("leancorpus.server.search.slow", "{query}", description: "Searches that reached the slow-query threshold.");

    internal static readonly Counter<long> CompletedOperations = Meter.CreateCounter<long>("leancorpus.server.operations.completed", "{operation}", description: "Long-running operations that finished, tagged by type and final state.");
}
