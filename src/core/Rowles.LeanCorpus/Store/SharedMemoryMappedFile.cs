using System.IO.MemoryMappedFiles;

namespace Rowles.LeanCorpus.Store;

/// <summary>A memory-mapped file that several inputs use, and that the last of them closes.</summary>
internal sealed class SharedMemoryMappedFile(MemoryMappedFile file) : IDisposable
{
    private int _references = 1;

    internal MemoryMappedFile File { get; } = file;

    /// <summary>Adds a user. The caller holds a reference already, so the file is still open.</summary>
    internal void AddReference() => Interlocked.Increment(ref _references);

    /// <summary>Gives up one reference.</summary>
    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) == 0)
            File.Dispose();
    }
}
