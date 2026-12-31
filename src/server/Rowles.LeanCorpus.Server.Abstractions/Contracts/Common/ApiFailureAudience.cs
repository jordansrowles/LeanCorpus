namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

/// <summary>Where a failure code can appear.</summary>
public enum ApiFailureAudience
{
    /// <summary>A failed request, over REST and gRPC.</summary>
    Request,

    /// <summary>Inside a successful answer, such as an operation status, and in the audit log.</summary>
    Embedded,

    /// <summary>Only an HTTP request that no endpoint accepted.</summary>
    Framework,

    /// <summary>Only inside Studio; the API never sends it.</summary>
    Studio,
}
