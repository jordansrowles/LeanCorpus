using System.Text;

namespace Rowles.LeanCorpus.Store;

/// <summary>
/// Writes a file through a same-directory temporary file and atomic replacement.
/// </summary>
internal static class IndexAtomicFileWriter
{
    public static void WriteText(string path, string contents, bool durable)
        => WriteText(path, contents, durable, syncDirectory: true);

    internal static void WriteText(string path, string contents, bool durable, bool syncDirectory,
        IAtomicWriteObserver? observer = null)
    {
        Write(path, durable, syncDirectory, stream =>
        {
            using var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true);
            writer.Write(contents);
            writer.Flush();
        }, observer);
    }

    public static void Write(string path, bool durable, Action<Stream> write)
        => Write(path, durable, syncDirectory: true, write);

    internal static void Write(string path, bool durable, bool syncDirectory, Action<Stream> write,
        IAtomicWriteObserver? observer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(write);
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.FileAtomicWrite);
        measurement?.SetTag(Diagnostics.FileSystemMeasurement.DurableTag, durable);
        if (durable)
            Diagnostics.FileSystemDiagnostics.RecordImmediateDurableAtomicWrite();

        // A unique same-directory name preserves atomic rename semantics while
        // allowing concurrent writers to different generations of the same file.
        var tempPath = string.Concat(path, ".", Guid.NewGuid().ToString("N"), ".tmp");
        try
        {
            observer?.OnStageStarted(AtomicWriteStage.TemporaryWrite);
            using (var stream = FileOpenRetry.CreateTrackedIndexFile(tempPath))
            {
                write(stream);
                // Arguments after ?. are evaluated only when an observer is present.
                observer?.OnTemporaryWritten(stream.Length);
                observer?.OnStageCompleted(AtomicWriteStage.TemporaryWrite);

                if (durable)
                {
                    observer?.OnStageStarted(AtomicWriteStage.TemporaryPersist);
                    FileOpenRetry.FlushToDisk(stream);
                }
            }
            if (durable)
                observer?.OnStageCompleted(AtomicWriteStage.TemporaryPersist);

            observer?.OnStageStarted(AtomicWriteStage.Publication);
            var publishedFile = FileOpenRetry.Move(tempPath, path, overwrite: true);
            observer?.OnStageCompleted(AtomicWriteStage.Publication);

            if (durable && syncDirectory)
            {
                observer?.OnStageStarted(AtomicWriteStage.DirectoryPersist);
                var result = DirectoryFsync.Sync(Path.GetDirectoryName(path) ?? string.Empty, strict: true);
                observer?.OnDirectoryPersisted(result);
                observer?.OnStageCompleted(AtomicWriteStage.DirectoryPersist);
            }

            if (durable)
                DirtyFileTracker.MarkSynced(publishedFile);
        }
        catch
        {
            try { FileOpenRetry.Delete(tempPath); } catch (Exception ex) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "atomic-write temp file cleanup"); }
            throw;
        }
    }
}

/// <summary>A stage of an atomic write, reported to an explicit observer.</summary>
internal enum AtomicWriteStage
{
    /// <summary>Creating and writing the temporary file.</summary>
    TemporaryWrite,

    /// <summary>Flushing the temporary file to storage and closing it.</summary>
    TemporaryPersist,

    /// <summary>Renaming the temporary file over the destination.</summary>
    Publication,

    /// <summary>Persisting the directory entry after the rename.</summary>
    DirectoryPersist,
}

/// <summary>
/// Observes one atomic write. Callers that own explicit diagnostics, such as a commit, pass an
/// observer; every other caller passes none and pays nothing.
/// </summary>
internal interface IAtomicWriteObserver
{
    void OnStageStarted(AtomicWriteStage stage);

    void OnStageCompleted(AtomicWriteStage stage);

    void OnTemporaryWritten(long bytes);

    void OnDirectoryPersisted(DirectorySyncResult result);
}
