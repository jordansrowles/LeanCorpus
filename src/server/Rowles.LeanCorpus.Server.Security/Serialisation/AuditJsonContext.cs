using System.Text.Json;
using System.Text.Json.Serialization;
using Rowles.LeanCorpus.Server.Security.Audit;

namespace Rowles.LeanCorpus.Server.Security.Serialisation;

/// <summary>Source-generated JSON metadata for audit log records.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AuditRecord))]
internal sealed partial class AuditJsonContext : JsonSerializerContext;
