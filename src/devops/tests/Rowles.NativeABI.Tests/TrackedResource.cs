namespace Rowles.NativeABI.Tests;

internal sealed class TrackedResource : IDisposable
{
    public int Releases;
    public void Dispose() => Releases++;
}
