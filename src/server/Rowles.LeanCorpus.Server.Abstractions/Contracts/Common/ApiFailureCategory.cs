namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

/// <summary>The kind of failure a code stands for. Each transport maps it to its own status.</summary>
public enum ApiFailureCategory
{
    /// <summary>The server failed, or the code is not known.</summary>
    Internal,

    /// <summary>The request is not valid and never will be.</summary>
    Validation,

    /// <summary>The request needs a confirmation or token it did not carry.</summary>
    ConfirmationRequired,

    /// <summary>Something the request names does not exist.</summary>
    NotFound,

    /// <summary>Something the request would create already exists.</summary>
    AlreadyExists,

    /// <summary>The current state does not allow the request.</summary>
    Precondition,

    /// <summary>Another change got in the way.</summary>
    Conflict,

    /// <summary>The caller is not signed in.</summary>
    Unauthenticated,

    /// <summary>The caller or this server may not do it.</summary>
    Forbidden,

    /// <summary>The request is larger than the server accepts.</summary>
    TooLarge,

    /// <summary>A limit on work at the same time is reached.</summary>
    CapacityReached,

    /// <summary>The server cannot do it at the moment.</summary>
    Unavailable,

    /// <summary>It took longer than the server waits.</summary>
    Timeout,

    /// <summary>The caller cancelled it.</summary>
    Cancelled,

    /// <summary>The server does not support it.</summary>
    Unsupported,
}
