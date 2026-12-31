using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Abstractions.Ports;

/// <summary>A caller that an in-process host has already authenticated, such as a Studio user acting through a live UI.</summary>
/// <param name="Caller">The verified caller identity.</param>
/// <param name="Transport">How the call reached the server, for audit, for example <c>studio</c>.</param>
/// <param name="CorrelationId">Optional correlation identifier for the action.</param>
/// <param name="RemoteAddress">Optional address of the user's connection.</param>
public sealed record InvocationCaller(CallerIdentity Caller, string Transport, string? CorrelationId = null, string? RemoteAddress = null);
