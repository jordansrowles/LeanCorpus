namespace Rowles.LeanCorpus.Store;

internal enum IndexInputCleanupStage : byte
{
    ReleasePointer,
    DisposeAccessor,
    DisposeMemoryMappedFile,
    ReleaseOwnerLease,
    ReleaseFileLease
}

/// <summary>A copy of one input's lifetime state, taken for a Store snapshot.</summary>
internal readonly record struct IndexInputDiagnosticState(
    string? FilePath,
    long FileOffset,
    long Length,
    long MappedBytes,
    int SharedSlices,
    int ActiveOperations,
    bool Released);
