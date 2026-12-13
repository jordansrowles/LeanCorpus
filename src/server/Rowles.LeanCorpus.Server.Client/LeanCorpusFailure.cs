using Grpc.Core;

namespace Rowles.LeanCorpus.Server.Client;

/// <summary>The LeanCorpus failure carried by a non-OK gRPC status.</summary>
/// <param name="Code">Contract failure code, for example <c>index_not_found</c> or <c>forbidden</c>.</param>
/// <param name="Message">Human-readable message.</param>
/// <param name="Retryable">Whether retrying the same call later may succeed.</param>
/// <param name="RequestId">Server request identifier for support and audit correlation.</param>
/// <param name="Status">The gRPC status code.</param>
public sealed record LeanCorpusFailure(string Code, string Message, bool Retryable, string? RequestId, StatusCode Status)
{
    /// <summary>Trailer carrying the contract failure code.</summary>
    public const string CodeTrailer = "leancorpus-failure-code";

    /// <summary>Trailer carrying whether the failure is retryable.</summary>
    public const string RetryableTrailer = "leancorpus-retryable";

    /// <summary>Trailer carrying the request identifier.</summary>
    public const string RequestIdTrailer = "leancorpus-request-id";

    /// <summary>Reads the LeanCorpus failure from an <see cref="RpcException"/>.</summary>
    public static LeanCorpusFailure FromException(RpcException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Metadata trailers = exception.Trailers;
        return new LeanCorpusFailure(
            trailers.GetValue(CodeTrailer) ?? exception.StatusCode.ToString(),
            exception.Status.Detail,
            string.Equals(trailers.GetValue(RetryableTrailer), "true", StringComparison.Ordinal),
            trailers.GetValue(RequestIdTrailer),
            exception.StatusCode);
    }
}
