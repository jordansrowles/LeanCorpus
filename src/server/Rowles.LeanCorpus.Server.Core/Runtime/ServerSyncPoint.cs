using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Storage;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

internal enum ServerSyncPoint
{
    BeforeRefresh,
    BeforeReceiptPublication,
    Reserved,
    BeforeSave
}

internal readonly record struct ServerSyncContext(
    object Owner, ServerSyncPoint Point, LocalCommitReceipt? Receipt = null,
    string? Name = null, ServerRegistry? Registry = null);

internal sealed class ServerSyncRegistration<T> : IDisposable where T : Delegate
{
    private readonly Action<ServerSyncRegistration<T>> _detach;
    internal T Callback { get; }

    internal ServerSyncRegistration(T callback, Action<ServerSyncRegistration<T>> detach)
    {
        Callback = callback;
        _detach = detach;
    }

    public void Dispose() => _detach(this);
}
