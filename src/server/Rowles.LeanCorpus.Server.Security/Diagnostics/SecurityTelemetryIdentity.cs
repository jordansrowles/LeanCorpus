namespace Rowles.LeanCorpus.Server.Security.Diagnostics;

/// <summary>Subscription identity for Security telemetry.</summary>
public static class SecurityTelemetryIdentity
{
    /// <summary>Producer version without build metadata.</summary>
    public static string Version => TelemetryBuildVersion.Value;
    /// <summary>Public metrics scope.</summary>
    public const string MeterName = "Rowles.LeanCorpus.Server.Security";
}
