namespace Rowles.LeanCorpus.Server.Abstractions.Ports;

/// <summary>
/// Carries an in-process caller across one awaited service call, for hosts whose actions do not arrive as HTTP requests.
/// </summary>
/// <remarks>
/// <para>
/// An interactive UI runs its actions on a long-lived connection rather than on a request, so the request-based
/// authentication provider cannot see who is acting. The host verifies the user itself, then wraps each call in
/// <see cref="Begin"/>; authentication providers and audit publishers read <see cref="Current"/> before falling back
/// to the request.
/// </para>
/// <para>
/// The scope flows with the asynchronous call and is restored when the returned handle is disposed, so concurrent
/// users never see each other's caller. Only trusted host code can set it: values must come from verified server
/// state, never from request data. <see cref="System.Threading.AsyncLocal{T}"/> values flow into tasks and timers
/// started inside the scope, so server code that starts long-lived background work suppresses execution context flow
/// there; that work acts for the operation context it was accepted with, not for this scope.
/// </para>
/// </remarks>
public static class InvocationCallerScope
{
    private static readonly AsyncLocal<InvocationCaller?> Ambient = new();

    /// <summary>Gets the caller for the current asynchronous flow, or <see langword="null"/> outside a scope.</summary>
    public static InvocationCaller? Current => Ambient.Value;

    /// <summary>Sets the caller until the returned handle is disposed, then restores the previous caller.</summary>
    public static IDisposable Begin(InvocationCaller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        InvocationCaller? previous = Ambient.Value;
        Ambient.Value = caller;
        return new Restore(previous);
    }

    private sealed class Restore(InvocationCaller? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Ambient.Value = previous;
        }
    }
}
