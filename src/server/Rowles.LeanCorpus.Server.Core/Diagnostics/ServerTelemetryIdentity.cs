namespace Rowles.LeanCorpus.Server.Core.Diagnostics;

/// <summary>Subscription identity for Server telemetry.</summary>
public static class ServerTelemetryIdentity
{
    /// <summary>Producer version without build metadata.</summary>
    public static string Version => TelemetryBuildVersion.Value;
    /// <summary>Public metrics scope.</summary>
    public const string MeterName = "Rowles.LeanCorpus.Server";
    /// <summary>Operational tracing scope.</summary>
    public const string ActivitySourceName = "Rowles.LeanCorpus.Server";
}
