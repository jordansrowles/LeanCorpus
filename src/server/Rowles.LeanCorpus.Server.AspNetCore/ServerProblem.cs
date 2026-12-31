using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.AspNetCore;

/// <summary>The body of a failed REST request: an RFC 9457 problem with the LeanCorpus failure in extension members.</summary>
/// <param name="Type">Where the code is documented, or <c>about:blank</c> for a code this version does not know.</param>
/// <param name="Title">The code's fixed description.</param>
/// <param name="Status">The HTTP status of the response.</param>
/// <param name="Detail">What was wrong with this request.</param>
/// <param name="Code">The failure code.</param>
/// <param name="Retryable">Whether the same request may succeed later.</param>
/// <param name="RequestId">The request identifier, also in the <c>X-Request-ID</c> header.</param>
/// <param name="Details">Structured details, when the code has them.</param>
internal sealed record ServerProblem(
    string Type,
    string Title,
    int Status,
    string Detail,
    string Code,
    bool Retryable,
    string RequestId,
    IReadOnlyDictionary<string, string>? Details);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ServerProblem))]
internal sealed partial class ServerProblemJsonContext : JsonSerializerContext;
