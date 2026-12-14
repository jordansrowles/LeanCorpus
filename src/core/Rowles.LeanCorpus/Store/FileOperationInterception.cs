namespace Rowles.LeanCorpus.Store;

internal enum FileOperation { Open, Delete, Move, Copy, SyncFile, SyncDirectory, Write, Flush, Read, Enumerate, MoveDirectory, DeleteDirectory }

internal interface IFileOperationObserver
{
    void Before(FileOperation operation, string path);
    void Completed(FileOperation operation, string path, string? source = null);
    void ReportFailure(Exception exception);
    IEnumerable<string> Enumerate(string path, IEnumerable<string> entries);
    Stream Wrap(string path, FileStream stream);
}

internal interface IInterceptedFile
{
    FileStream File { get; }
    void FlushToDisk();
}

/// <summary>Test registrations follow the directory across existing worker threads.</summary>
internal static class FileOperationInterception
{
    private static readonly object Gate = new();
    private static Registration[] _active = [];
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static IDisposable Register(string root, IFileOperationObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(root) || Path.GetDirectoryName(root) is null)
            throw new ArgumentException("An owned directory is required.", nameof(root));
        lock (Gate)
        {
            if (_active.Any(item => item.Root.Equals(root, Comparison)))
                throw new InvalidOperationException("This directory already has an observer.");
            var entry = new Registration(root, observer);
            Volatile.Write(ref _active, _active.Append(entry).OrderByDescending(item => item.Root.Length).ToArray());
            return entry;
        }
    }

    internal static IFileOperationObserver? Resolve(string path)
    {
        var entries = Volatile.Read(ref _active);
        if (entries.Length == 0)
            return null;

        string full = Path.GetFullPath(path);
        foreach (var entry in entries)
        {
            if (full.Equals(entry.Root, Comparison) || full.StartsWith(entry.Prefix, Comparison))
            {
                for (string? current = full; current is not null && current.Length >= entry.Root.Length;
                     current = Path.GetDirectoryName(current))
                {
                    if (new FileInfo(current).LinkTarget is not null)
                        throw new IOException("A registered file operation cannot traverse a symbolic link.");
                }
                return entry.Observer;
            }
        }
        return null;
    }

    /// <summary>
    /// Notifies an observer that an operation completed. The operation has already happened, so an
    /// observer failure is reported to the observer and never reaches a retry loop or the writer.
    /// </summary>
    internal static void Complete(IFileOperationObserver? observer, FileOperation operation, string path, string? source = null)
    {
        if (observer is null)
            return;
        try { observer.Completed(operation, path, source); }
        catch (Exception exception)
        {
            try { observer.ReportFailure(exception); }
            catch (Exception secondary) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(secondary, "file operation observer"); }
        }
    }

    internal static Stream Wrap(IFileOperationObserver? observer, string path, FileStream stream)
    {
        if (observer is null)
            return stream;
        try { return observer.Wrap(path, stream); }
        catch { stream.Dispose(); throw; }
    }

    internal static FileStream Underlying(Stream stream) =>
        stream is IInterceptedFile wrapper ? wrapper.File : (FileStream)stream;

    private sealed class Registration(string root, IFileOperationObserver observer) : IDisposable
    {
        internal string Root { get; } = root;
        internal string Prefix { get; } = root + Path.DirectorySeparatorChar;
        internal IFileOperationObserver Observer { get; } = observer;
        public void Dispose()
        {
            lock (Gate)
                Volatile.Write(ref _active, _active.Where(entry => entry != this).ToArray());
        }
    }
}
