namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

/// <summary>What one failure code means.</summary>
/// <param name="Code">The code, one of <see cref="ApiFailureCodes"/>.</param>
/// <param name="Category">What kind of failure it is.</param>
/// <param name="Title">A short, fixed sentence without details of the request.</param>
/// <param name="Retry">What a caller should know before trying again.</param>
/// <param name="Audience">Where the code can appear.</param>
/// <param name="DetailKeys">The keys its <see cref="ApiFailure.Details"/> may use; <see langword="null"/> for none.</param>
public sealed record ApiFailureDefinition(
    string Code,
    ApiFailureCategory Category,
    string Title,
    ApiFailureRetry Retry,
    ApiFailureAudience Audience,
    IReadOnlyList<string>? DetailKeys = null);
