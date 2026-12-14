namespace Rowles.LeanCorpus.Server.Core.Runtime;

internal sealed class ServerSyncSlot<T> where T : Delegate
{
    private Registration? _current;

    internal T? Callback => Volatile.Read(ref _current)?.Callback;

    internal IDisposable Register(T callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var registration = new Registration(this, callback);
        if (Interlocked.CompareExchange(ref _current, registration, null) is not null)
            throw new InvalidOperationException("A sync point observer is already attached.");
        return registration;
    }

    private sealed class Registration(ServerSyncSlot<T> slot, T callback) : IDisposable
    {
        internal T Callback { get; } = callback;
        public void Dispose() => Interlocked.CompareExchange(ref slot._current, null, this);
    }
}
