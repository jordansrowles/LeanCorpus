using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>The outcome of query validation.</summary>
/// <param name="Valid">Whether the query would run.</param>
/// <param name="Description">The engine query the definition translates to, when it is valid.</param>
/// <param name="Failure">Why the query would be rejected, when it is not valid.</param>
public sealed record ValidateQueryResponse(bool Valid, string? Description = null, ApiFailure? Failure = null);
