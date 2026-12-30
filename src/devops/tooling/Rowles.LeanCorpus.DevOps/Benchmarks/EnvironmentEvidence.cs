using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.DevOps.Benchmarks;

/// <summary>
/// Versioned environment and provenance evidence for a benchmark run (ADR055). Filesystem results
/// mean little without the machine and storage stack that produced them, so every local run records
/// what can be determined and states <c>unknown</c> for what cannot, rather than omitting it.
/// </summary>
/// <remarks>
/// <see cref="EnvironmentInstanceId"/> identifies one machine allocation. Repeated launches on the same
/// allocation share it, so an analysis treats their observations as nested rather than independent.
/// The hierarchy is environment instance, then launch (<see cref="LaunchId"/>, the run ID), then
/// workload cell, then observation.
/// </remarks>
internal sealed record EnvironmentEvidence
{
    internal const int CurrentSchemaVersion = 1;
    internal const string Unknown = "unknown";
    internal const string InstanceOverrideVariable = "LEANCORPUS_ENVIRONMENT_INSTANCE_ID";
    internal const string FileName = "environment.json";

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string EnvironmentInstanceId { get; init; }
    public required string EnvironmentInstanceSource { get; init; }
    public required string LaunchId { get; init; }
    public required DateTimeOffset CapturedAtUtc { get; init; }
    public required EnvironmentSource Source { get; init; }
    public required EnvironmentRuntime Runtime { get; init; }
    public required EnvironmentOperatingSystem OperatingSystem { get; init; }
    public required EnvironmentHardware Hardware { get; init; }
    public required EnvironmentStorage Storage { get; init; }
    public required EnvironmentVirtualisation Virtualisation { get; init; }
    public required EnvironmentRunner Runner { get; init; }

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>Captures the evidence for a run whose benchmark data lives under <paramref name="storagePath"/>.</summary>
    internal static EnvironmentEvidence Capture(
        Guid runId,
        string? sourceCommit,
        string? sourceBranch,
        bool? sourceDirty,
        string? sdkVersion,
        string? targetFramework,
        string storagePath,
        IEnvironmentProbe? probe = null)
    {
        probe ??= SystemEnvironmentProbe.Instance;
        var host = BenchmarkHostIdentity.Capture();
        var (instanceId, instanceSource) = ResolveInstanceId(probe);
        return new EnvironmentEvidence
        {
            EnvironmentInstanceId = instanceId,
            EnvironmentInstanceSource = instanceSource,
            LaunchId = runId.ToString("D"),
            CapturedAtUtc = DateTimeOffset.UtcNow,
            Source = new EnvironmentSource(
                OrUnknown(sourceCommit),
                OrUnknown(sourceBranch),
                sourceDirty switch { true => "dirty", false => "clean", null => Unknown }),
            Runtime = new EnvironmentRuntime(
                OrUnknown(targetFramework),
                OrUnknown(sdkVersion),
                RuntimeInformation.RuntimeIdentifier,
                RuntimeInformation.FrameworkDescription),
            OperatingSystem = new EnvironmentOperatingSystem(
                host.OsDescription,
                Environment.OSVersion.Version.ToString(),
                RuntimeInformation.ProcessArchitecture.ToString(),
                RuntimeInformation.OSArchitecture.ToString()),
            Hardware = new EnvironmentHardware(
                Environment.ProcessorCount,
                OrUnknown(host.CpuIdentifier),
                GC.GetGCMemoryInfo().TotalAvailableMemoryBytes is > 0 and var memory
                    ? memory.ToString(CultureInfo.InvariantCulture)
                    : Unknown,
                host.FingerprintSha256),
            Storage = CaptureStorage(storagePath, probe),
            Virtualisation = CaptureVirtualisation(probe),
            Runner = CaptureRunner(probe),
        };
    }

    internal async Task WriteAsync(string runDirectory, CancellationToken cancellationToken)
    {
        var path = Path.Combine(runDirectory, FileName);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(this, SerializerOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Checks a written evidence file against the current schema; returns a failure or null.</summary>
    internal static string? Validate(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            if (!root.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != CurrentSchemaVersion)
                return $"Environment evidence '{path}' does not declare schema version {CurrentSchemaVersion}.";
            foreach (var section in new[] { "source", "runtime", "operatingSystem", "hardware", "storage", "virtualisation", "runner" })
            {
                if (!root.TryGetProperty(section, out var value) || value.ValueKind != JsonValueKind.Object)
                    return $"Environment evidence '{path}' is missing the '{section}' section.";
            }
            foreach (var field in new[] { "environmentInstanceId", "environmentInstanceSource", "launchId" })
            {
                if (!root.TryGetProperty(field, out var value) || string.IsNullOrWhiteSpace(value.GetString()))
                    return $"Environment evidence '{path}' is missing '{field}'.";
            }
            return null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or FormatException)
        {
            return $"Environment evidence '{path}' could not be read: {exception.Message}";
        }
    }

    /// <summary>
    /// An explicit override wins, so external runners can name their allocation. On Linux the boot ID
    /// changes whenever a machine allocation boots, so hashing it with the machine ID identifies one
    /// allocation without exposing either value. Elsewhere the identity is per launch and says so.
    /// </summary>
    internal static (string Id, string Source) ResolveInstanceId(IEnvironmentProbe probe)
    {
        if (probe.GetEnvironmentVariable(InstanceOverrideVariable) is { Length: > 0 } configured)
            return (configured.Trim(), "override");

        if (probe.ReadFirstLine("/proc/sys/kernel/random/boot_id") is { Length: > 0 } bootId)
        {
            string machineId = probe.ReadFirstLine("/etc/machine-id") ?? string.Empty;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"leancorpus-environment|{machineId}|{bootId}"));
            return (Convert.ToHexString(hash, 0, 16).ToLowerInvariant(), "linux-boot");
        }

        return (Guid.NewGuid().ToString("N"), "launch");
    }

    private static EnvironmentStorage CaptureStorage(string storagePath, IEnvironmentProbe probe)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(storagePath)) ?? string.Empty;
            var drive = probe.GetDrive(storagePath);
            return new EnvironmentStorage(
                OrUnknown(drive?.FileSystem),
                OrUnknown(drive?.VolumeRoot ?? root),
                drive?.TotalBytes is > 0 ? drive.TotalBytes.Value.ToString(CultureInfo.InvariantCulture) : Unknown,
                drive?.AvailableBytes is >= 0 ? drive.AvailableBytes.Value.ToString(CultureInfo.InvariantCulture) : Unknown);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new EnvironmentStorage(Unknown, Unknown, Unknown, Unknown);
        }
    }

    private static EnvironmentVirtualisation CaptureVirtualisation(IEnvironmentProbe probe)
    {
        string vendor = OrUnknown(probe.ReadFirstLine("/sys/class/dmi/id/sys_vendor"));
        string product = OrUnknown(probe.ReadFirstLine("/sys/class/dmi/id/product_name"));
        bool? hypervisorFlag = probe.ReadCpuFlags() is { } flags ? flags.Contains("hypervisor") : null;
        string hypervisor = ClassifyHypervisor(vendor, product);
        string classification = hypervisorFlag switch
        {
            true => "virtual",
            false => "bare-metal",
            null => hypervisor == Unknown ? Unknown : "virtual",
        };
        return new EnvironmentVirtualisation(classification, hypervisor, vendor, product);
    }

    internal static string ClassifyHypervisor(string vendor, string product)
    {
        string combined = $"{vendor} {product}";
        if (combined.Contains("QEMU", StringComparison.OrdinalIgnoreCase) || combined.Contains("KVM", StringComparison.OrdinalIgnoreCase))
            return "kvm";
        if (combined.Contains("Microsoft Corporation", StringComparison.OrdinalIgnoreCase) &&
            combined.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
            return "hyper-v";
        if (combined.Contains("VMware", StringComparison.OrdinalIgnoreCase))
            return "vmware";
        if (combined.Contains("Amazon EC2", StringComparison.OrdinalIgnoreCase))
            return "aws-nitro";
        if (combined.Contains("Google", StringComparison.OrdinalIgnoreCase))
            return "gce";
        if (combined.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase))
            return "virtualbox";
        return Unknown;
    }

    private static EnvironmentRunner CaptureRunner(IEnvironmentProbe probe)
    {
        if (string.Equals(probe.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return new EnvironmentRunner(
                "github-actions",
                OrUnknown(probe.GetEnvironmentVariable("RUNNER_ENVIRONMENT")),
                OrUnknown(probe.GetEnvironmentVariable("ImageOS")),
                OrUnknown(probe.GetEnvironmentVariable("ImageVersion")));
        }

        return new EnvironmentRunner("local", Unknown, Unknown, Unknown);
    }

    private static string OrUnknown(string? value) => string.IsNullOrWhiteSpace(value) ? Unknown : value.Trim();
}

internal sealed record EnvironmentSource(string Commit, string Branch, string WorkingTree);

/// <summary>
/// The benchmark children's target framework and the SDK that built them. <see cref="DevOpsHostFramework"/>
/// is the runtime of the DevOps process that captured this evidence, not of the benchmarks.
/// </summary>
internal sealed record EnvironmentRuntime(string TargetFramework, string SdkVersion, string RuntimeIdentifier, string DevOpsHostFramework);

internal sealed record EnvironmentOperatingSystem(string Description, string Version, string ProcessArchitecture, string OsArchitecture);

internal sealed record EnvironmentHardware(int LogicalProcessors, string CpuModel, string TotalMemoryBytes, string HostFingerprintSha256);

internal sealed record EnvironmentStorage(string FileSystem, string VolumeRoot, string TotalBytes, string AvailableBytes);

internal sealed record EnvironmentVirtualisation(string Classification, string Hypervisor, string Vendor, string Product);

internal sealed record EnvironmentRunner(
    string Provider,
    [property: JsonPropertyName("environment")] string RunnerEnvironment,
    string Image,
    string ImageVersion);

/// <summary>A drive description read for environment evidence.</summary>
internal sealed record EnvironmentDrive(string? FileSystem, string? VolumeRoot, long? TotalBytes, long? AvailableBytes);

/// <summary>Reads the host for <see cref="EnvironmentEvidence"/>; replaced in tests.</summary>
internal interface IEnvironmentProbe
{
    string? GetEnvironmentVariable(string name);

    string? ReadFirstLine(string path);

    IReadOnlySet<string>? ReadCpuFlags();

    EnvironmentDrive? GetDrive(string path);
}

internal sealed class SystemEnvironmentProbe : IEnvironmentProbe
{
    internal static SystemEnvironmentProbe Instance { get; } = new();

    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);

    public string? ReadFirstLine(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlySet<string>? ReadCpuFlags()
    {
        if (!OperatingSystem.IsLinux())
            return null;
        try
        {
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("flags", StringComparison.Ordinal) && line.IndexOf(':') is var separator and > 0)
                    return line[(separator + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            }
            return new HashSet<string>(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public EnvironmentDrive? GetDrive(string path)
    {
        string full = Path.GetFullPath(path);
        DriveInfo? best = null;
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady)
                continue;
            string root = drive.RootDirectory.FullName;
            bool contains = full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            if (contains && (best is null || root.Length > best.RootDirectory.FullName.Length))
                best = drive;
        }

        return best is null
            ? null
            : new EnvironmentDrive(best.DriveFormat, best.RootDirectory.FullName, best.TotalSize, best.AvailableFreeSpace);
    }
}
