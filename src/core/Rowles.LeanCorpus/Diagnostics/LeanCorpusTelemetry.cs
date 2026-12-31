namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>Stable subscription names for engine diagnostics.</summary>
public static class LeanCorpusTelemetry
{
    /// <summary>Engine measurements.</summary>
    public const string MeterName = "Rowles.LeanCorpus";
    /// <summary>Operational spans.</summary>
    public const string ActivitySourceName = "Rowles.LeanCorpus";
    /// <summary>High-volume storage investigation spans.</summary>
    public const string InvestigationActivitySourceName = "Rowles.LeanCorpus.FileSystem";
    /// <summary>Assembly informational version without build metadata.</summary>
    public static string Version => TelemetryBuildVersion.Value;
}
