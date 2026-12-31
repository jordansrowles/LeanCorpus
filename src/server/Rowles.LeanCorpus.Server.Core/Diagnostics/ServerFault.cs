using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics;

/// <summary>An unexpected exception behind a failure whose message leaves out the cause.</summary>
/// <param name="RequestId">The request that failed, or that started the operation.</param>
/// <param name="OperationId">The long-running operation that failed; <see langword="null"/> for a request.</param>
/// <param name="Operation">What the request or operation was doing.</param>
/// <param name="Exception">The cause. Its message can contain paths, so it is for the server's log only.</param>
public sealed record ServerFault(string RequestId, string? OperationId, OperationKind Operation, Exception Exception);
