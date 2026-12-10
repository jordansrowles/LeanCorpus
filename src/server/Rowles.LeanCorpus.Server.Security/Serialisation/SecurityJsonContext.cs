using System.Text.Json;
using System.Text.Json.Serialization;
using Rowles.LeanCorpus.Server.Security.Storage;

namespace Rowles.LeanCorpus.Server.Security.Serialisation;

/// <summary>Source-generated JSON metadata for the persisted security document.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(SecurityDocument))]
internal sealed partial class SecurityJsonContext : JsonSerializerContext;
