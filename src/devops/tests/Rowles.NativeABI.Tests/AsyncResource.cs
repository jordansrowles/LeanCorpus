namespace Rowles.NativeABI.Tests;

internal sealed class AsyncResource : IAsyncDisposable
{
    public int Releases { get; private set; }

    public async ValueTask DisposeAsync()
    {
        await Task.Yield();
        Releases++;
    }
}
