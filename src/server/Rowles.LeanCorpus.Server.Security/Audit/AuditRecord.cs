using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Security.Audit;

/// <summary>One line of the server audit log. Request payloads are never recorded.</summary>
/// <param name="TimeUtc">When the event was recorded.</param>
/// <param name="RequestId">Server request identifier.</param>
/// <param name="CorrelationId">Caller or trace correlation identifier.</param>
/// <param name="Operation">Operation kind.</param>
/// <param name="IndexName">Index, when the operation targets one.</param>
/// <param name="Subject">Authenticated subject (<c>user:name</c> or <c>apikey:id</c>) or <c>anonymous</c>.</param>
/// <param name="Scheme">Authentication scheme.</param>
/// <param name="Roles">Roles held by the caller.</param>
/// <param name="Transport">grpc, rest, studio or internal.</param>
/// <param name="RemoteAddress">Remote IP address when known.</param>
/// <param name="Succeeded">Whether the operation succeeded.</param>
/// <param name="FailureCode">Failure code when it did not.</param>
/// <param name="Detail">Optional non-secret detail, for example the target user of a security change.</param>
public sealed record AuditRecord(
    DateTimeOffset TimeUtc,
    string RequestId,
    string? CorrelationId,
    string Operation,
    string? IndexName,
    string Subject,
    string? Scheme,
    IReadOnlyList<string> Roles,
    string Transport,
    string? RemoteAddress,
    bool Succeeded,
    string? FailureCode,
    string? Detail);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AuditRecord))]
internal sealed partial class AuditJsonContext : JsonSerializerContext;
