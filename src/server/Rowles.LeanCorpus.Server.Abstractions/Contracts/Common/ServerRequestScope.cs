namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

/// <summary>
/// Lets a transport name the request it was serving when something failed unexpectedly. The transport begins a scope for
/// each call, the server records each request's identifier in it, and the transport reports the last one recorded.
/// </summary>
public sealed class ServerRequestScope
{
    private static readonly AsyncLocal<ServerRequestScope?> s_current = new();
    private string? _requestId;

    private ServerRequestScope()
    {
    }

    /// <summary>Gets the scope of the current call, or <see langword="null"/> outside a transport.</summary>
    public static ServerRequestScope? Current => s_current.Value;

    /// <summary>Gets the last recorded identifier. A call that failed before the server saw it gets one of its own.</summary>
    public string RequestId => _requestId ??= NewRequestId();

    /// <summary>Begins the scope of one call. It ends with the calling asynchronous method.</summary>
    public static ServerRequestScope Begin() => s_current.Value = new ServerRequestScope();

    /// <summary>Records the identifier of the request the call is now running.</summary>
    /// <param name="requestId">The request identifier.</param>
    public static void Record(string requestId)
    {
        if (s_current.Value is { } scope)
            scope._requestId = requestId;
    }

    /// <summary>Creates a request identifier.</summary>
    public static string NewRequestId() => Guid.NewGuid().ToString("N");
}
