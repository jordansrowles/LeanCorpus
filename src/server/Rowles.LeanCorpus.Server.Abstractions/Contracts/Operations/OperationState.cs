using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>Where an operation is in its lifecycle. Succeeded, Failed and Cancelled are terminal.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OperationState>))]
public enum OperationState
{
    /// <summary>Accepted and waiting for a slot or for its target to be free.</summary>
    Queued,

    /// <summary>Running.</summary>
    Running,

    /// <summary>Cancellation was requested; the operation stops at its next safe point.</summary>
    Cancelling,

    /// <summary>Finished; the result is available.</summary>
    Succeeded,

    /// <summary>Stopped with a failure, including an interruption by a server restart.</summary>
    Failed,

    /// <summary>Stopped by a cancellation request. Work already published stays, such as the documents a reindex copied.</summary>
    Cancelled,
}
