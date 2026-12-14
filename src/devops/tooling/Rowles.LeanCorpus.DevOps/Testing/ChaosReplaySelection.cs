using System.Text.Json;

namespace Rowles.LeanCorpus.DevOps.Testing;

internal static class ChaosReplaySelection
{
    internal static string Filter(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null || file.Length is 0 or > 65_536)
            throw new InvalidDataException("Expected a regular JSON file of at most 64 KiB.");

        using var json = JsonDocument.Parse(File.ReadAllText(path));
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("Kind", out var kind) || kind.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Missing replay kind.");

        string target = kind.GetString() switch
        {
            "Codec" => "CodecChaosTests.ReplayCodecCase",
            "Frame" => "CodecChaosTests.ReplayCataloguedFrame",
            "Storage" => "StorageMatrixTests.ReplayStorageCase",
            "Recovery" => "RecoveryCommandTests.ReplayRecoveryCase",
            _ => throw new InvalidDataException("Unsupported replay kind.")
        };
        return $"FullyQualifiedName~{target}";
    }
}
