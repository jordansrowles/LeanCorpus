namespace Rowles.LeanCorpus.OrchardCore.Search.Diagnostics;

/// <summary>Subscription identity for Orchard telemetry.</summary>
public static class OrchardTelemetryIdentity
{
    /// <summary>Producer version without build metadata.</summary>
    public static string Version => TelemetryBuildVersion.Value;
    /// <summary>Operational tracing scope.</summary>
    public const string ActivitySourceName = "Rowles.LeanCorpus.OrchardCore.Search";
    internal const string SharedClose = "leancorpus.orchard.shared.close";
    internal const string Ownership = "leancorpus.orchard.ownership";

    internal static class Tracing
    {
        internal static readonly System.Diagnostics.ActivitySource Source = new(ActivitySourceName, Version);
    }
}
