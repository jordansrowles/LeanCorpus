namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

/// <summary>Counts file operations across one or more plans and fails every one from a chosen operation onwards.</summary>
internal sealed class StorageStop(int operation)
{
    private int _count;
    internal int Count => Volatile.Read(ref _count);
    internal bool Stopped => Count >= operation;

    internal void Hit()
    {
        if (Interlocked.Increment(ref _count) >= operation)
            throw new IOException("Storage has stopped.");
    }
}
