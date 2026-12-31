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

    /// <summary>Trailer carrying the token that confirms a change refused with <c>confirmation_required</c>.</summary>
    public const string ConfirmationTokenTrailer = "leancorpus-confirmation-token";

    private const int MaximumTokenLength = 1024;
    private const int MaximumCodeLength = 64;
    private const int MaximumRequestIdLength = 128;

    /// <summary>
    /// Gets whether the Server itself reported the failure. When it is <see langword="false"/>, the call failed on the
    /// way, for example because the connection was lost or the deadline passed, and <see cref="Code"/> is only the name
    /// of the gRPC status.
    /// </summary>
    public bool IsServerFailure { get; init; }

    /// <summary>
    /// Gets whether a write that ended with this failure may still have been applied. Check the index, or send the same
    /// write again with the same idempotency key, rather than assume either.
    /// </summary>
    public bool MayHaveBeenApplied => Status switch
    {
        StatusCode.Cancelled or StatusCode.DeadlineExceeded or StatusCode.Internal or StatusCode.Unknown or StatusCode.DataLoss => true,
        StatusCode.Unavailable => !IsServerFailure,
        _ => false,
    };

    /// <summary>
    /// Gets the token that confirms the change, when <see cref="Code"/> is <c>confirmation_required</c>. Send the same
    /// request again with it.
    /// </summary>
    public string? ConfirmationToken { get; init; }

    /// <summary>Reads the LeanCorpus failure from an <see cref="RpcException"/>.</summary>
    /// <remarks>
    /// Codes this version does not know are kept. A trailer that is missing, malformed or sent more than once with
    /// different values counts as missing, so reading a failure never throws or hides the exception.
    /// </remarks>
    /// <param name="exception">The exception a call ended with.</param>
    public static LeanCorpusFailure FromException(RpcException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Metadata trailers = exception.Trailers;
        string? code = Read(trailers, CodeTrailer, MaximumCodeLength, static character => character is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');
        return new LeanCorpusFailure(
            code ?? exception.StatusCode.ToString(),
            exception.Status.Detail,
            string.Equals(Read(trailers, RetryableTrailer, 5, char.IsAsciiLetterLower), "true", StringComparison.Ordinal),
            Read(trailers, RequestIdTrailer, MaximumRequestIdLength, static character => character is > ' ' and <= '~'),
            exception.StatusCode)
        {
            IsServerFailure = code is not null,
            ConfirmationToken = Read(trailers, ConfirmationTokenTrailer, MaximumTokenLength, static character => character is > ' ' and <= '~')
        };
    }

    private static string? Read(Metadata trailers, string key, int maximumLength, Func<char, bool> isAllowed)
    {
        string? found = null;
        foreach (Metadata.Entry entry in trailers.GetAll(key))
        {
            if (entry.IsBinary || (found is not null && found != entry.Value))
                return null;
            found = entry.Value;
        }
        return found is { Length: > 0 } && found.Length <= maximumLength && found.All(isAllowed) ? found : null;
    }
}
