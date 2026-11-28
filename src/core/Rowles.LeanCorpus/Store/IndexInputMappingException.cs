namespace Rowles.LeanCorpus.Store;

/// <summary>
/// Reports that a file opened successfully but could not be memory-mapped, for example because
/// address space, memory or the platform's mapping limit is exhausted. The file's contents were
/// never examined, so the failure says nothing about whether the data is valid.
/// </summary>
internal sealed class IndexInputMappingException : IOException
{
    internal IndexInputMappingException(string filePath, long length, Exception innerException)
        : base($"Memory-mapping '{Path.GetFileName(filePath)}' ({length} bytes) failed: {innerException.Message}", innerException)
    {
        FilePath = filePath;
        HResult = innerException.HResult;
    }

    /// <summary>Gets the full path of the file that could not be mapped.</summary>
    internal string FilePath { get; }
}
