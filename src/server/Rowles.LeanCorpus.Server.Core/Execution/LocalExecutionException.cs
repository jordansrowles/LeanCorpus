using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Core.Execution;

internal sealed class LocalExecutionException(ApiFailure failure) : Exception(failure.Message)
{
    internal ApiFailure Failure { get; } = failure;

    /// <summary>Gets the partial result a failed long-running operation still reports, such as what it copied.</summary>
    internal JsonElement? Result { get; init; }
}
