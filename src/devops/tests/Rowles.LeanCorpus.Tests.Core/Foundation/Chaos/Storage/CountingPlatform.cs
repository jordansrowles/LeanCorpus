namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

internal sealed class CountingPlatform : IPlatformFileSystem
{
    internal int Successes;
    public void SyncFile(string path) => Successes++;
    public DirectorySyncResult SyncDirectory(string path) => DirectorySyncResult.Succeeded;
    public bool IsTransient(Exception exception) => exception.HResult == unchecked((int)0x80070020);
}
