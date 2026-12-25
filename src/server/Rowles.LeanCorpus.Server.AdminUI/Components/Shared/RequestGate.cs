namespace Rowles.LeanCorpus.Server.AdminUI.Components.Shared;

/// <summary>
/// Gives each request a view starts its own cancellation token and cancels the one before it, so a slow earlier
/// response can never overwrite a newer one, and disposing the view cancels whatever is still pending.
/// </summary>
public sealed class RequestGate : IDisposable
{
    private CancellationTokenSource? _current;
    private bool _disposed;

    /// <summary>Cancels any pending request and returns the token for a new one.</summary>
    public CancellationToken Next()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancellationTokenSource next = new();
        CancellationTokenSource? previous = Interlocked.Exchange(ref _current, next);
        previous?.Cancel();
        previous?.Dispose();
        return next.Token;
    }

    /// <summary>Returns whether the token belongs to the latest request and has not been cancelled.</summary>
    public bool IsCurrent(CancellationToken token)
    {
        CancellationTokenSource? current = Volatile.Read(ref _current);
        return !_disposed && current is not null && current.Token == token && !token.IsCancellationRequested;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancellationTokenSource? current = Interlocked.Exchange(ref _current, null);
        current?.Cancel();
        current?.Dispose();
    }
}
