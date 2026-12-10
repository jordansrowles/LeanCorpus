using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.DevOps.Labs;

internal static class LabRuntimePolicy
{
    public static Dictionary<string, string?> EnvironmentOverrides()
    {
        var result = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            if (!name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("COMPlus_", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("COR_", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Contains("HeapHardLimit", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Inherited heap hard limit is unsupported: {name}");
            // Preserve host location, CLI storage and bundle extraction, never runtime tuning.
            if (name is "DOTNET_ROOT" or "DOTNET_ROOT_X64" or "DOTNET_ROOT_ARM64" or "DOTNET_CLI_HOME" or "DOTNET_BUNDLE_EXTRACT_BASE_DIR") continue;
            result[name] = null;
        }
        return result;
    }

    public static byte[] PrivateConfiguration(string publishedPath, string framework, string runtimeVersion, Dictionary<string, JsonElement> overrides)
    {
        var root = JsonNode.Parse(File.ReadAllBytes(publishedPath))?.AsObject() ?? throw new InvalidDataException("Missing runtimeconfig.");
        var options = root["runtimeOptions"]?.AsObject() ?? throw new InvalidDataException("Missing runtimeOptions.");
        LabPlanner.Require(options["tfm"]?.GetValue<string>() == framework, "Published framework does not match the definition.");
        LabPlanner.Require(options["frameworks"] is null && options["includedFrameworks"] is null &&
            options["framework"]?["name"]?.GetValue<string>() == "Microsoft.NETCore.App", "Only a single Microsoft.NETCore.App framework is supported.");
        LabPlanner.Require(options["additionalProbingPaths"] is null, "Development probing overrides are unsupported.");
        var config = options["configProperties"] as JsonObject ?? new JsonObject();
        foreach (var key in config.Select(x => x.Key))
            LabPlanner.Require(!key.Contains("HeapHardLimit", StringComparison.OrdinalIgnoreCase), "Published heap hard limits are unsupported.");
        foreach (var (name, value) in overrides) config[name] = JsonNode.Parse(value.GetRawText());
        options["configProperties"] = config;
        options["framework"]!["version"] = runtimeVersion;
        options["rollForward"] = "Disable";
        return JsonSerializer.SerializeToUtf8Bytes(root, LabProtocol.Json);
    }

    public static string DotNetHost()
    {
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            var candidate = Path.GetFullPath(Path.Combine(entry, name));
            if (File.Exists(candidate)) return new FileInfo(candidate).ResolveLinkTarget(true)?.FullName ?? candidate;
        }
        throw new InvalidDataException("Could not resolve the dotnet host from PATH.");
    }
}
