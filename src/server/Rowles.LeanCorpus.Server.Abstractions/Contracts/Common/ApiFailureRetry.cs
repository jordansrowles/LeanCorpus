namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

/// <summary>What a caller should know before sending a failed request again.</summary>
public enum ApiFailureRetry
{
    /// <summary>The same request fails again until something about it or the server changes.</summary>
    Never,

    /// <summary>The request changed nothing, so it can be sent again after a pause.</summary>
    Later,

    /// <summary>Some or all of the work may have been done. Check the result before trying again.</summary>
    CheckFirst,
}
