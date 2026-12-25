using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>The state of one long-running operation.</summary>
/// <param name="OperationId">The server-assigned identifier.</param>
/// <param name="Type">What the operation does.</param>
/// <param name="Target">The index or backup the operation works on.</param>
/// <param name="Actor">The caller that started the operation.</param>
/// <param name="State">The lifecycle state.</param>
/// <param name="CreatedUtc">When the operation was accepted.</param>
/// <param name="StartedUtc">When it started running.</param>
/// <param name="CompletedUtc">When it reached a terminal state.</param>
/// <param name="Progress">The latest progress report.</param>
/// <param name="Result">The type-specific result once succeeded, for example a <see cref="BackupResult"/>; a failed reindex that did not move its alias also reports what it copied.</param>
/// <param name="Failure">Why the operation failed.</param>
public sealed record OperationStatus(
    string OperationId,
    OperationType Type,
    string Target,
    string Actor,
    OperationState State,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? StartedUtc = null,
    DateTimeOffset? CompletedUtc = null,
    OperationProgress? Progress = null,
    JsonElement? Result = null,
    ApiFailure? Failure = null)
{
    /// <summary>Gets whether the operation has finished.</summary>
    public bool IsTerminal => State is OperationState.Succeeded or OperationState.Failed or OperationState.Cancelled;
}
