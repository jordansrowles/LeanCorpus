using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.AdminUI.Components.Workbench;

/// <summary>What one workbench run returned: a failure, or the response as JSON.</summary>
/// <param name="Failure">Why the action failed, or <see langword="null"/> when it succeeded.</param>
/// <param name="RequestId">The correlation identifier of the call.</param>
/// <param name="Result">The response, written with the server's own contract serialiser.</param>
public sealed record WorkbenchOutcome(ApiFailure? Failure, string? RequestId, JsonElement? Result);
