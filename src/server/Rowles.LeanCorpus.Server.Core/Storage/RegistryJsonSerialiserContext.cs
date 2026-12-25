using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Core.Storage;

/// <summary>Provides Native AOT-safe JSON metadata for the local server registry.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ServerRegistry))]
[JsonSerializable(typeof(Rowles.LeanCorpus.Server.Core.Operations.OperationStoreFile))]
[JsonSerializable(typeof(Rowles.LeanCorpus.Server.Core.Operations.ServerBackupDescriptor))]
[JsonSerializable(typeof(Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry.TelemetryStateFile))]
internal partial class RegistryJsonSerialiserContext : JsonSerializerContext;
