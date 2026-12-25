using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Rowles.LeanCorpus.Store;

/// <summary>
/// Shared helper for file I/O with transient retry on Windows.
/// </summary>
/// <remarks>
/// On Windows, freshly flushed files can be briefly locked by antivirus
/// real-time scanners intercepting FlushFileBuffers. Read, move, delete,
/// and copy operations retry a few times to absorb these transient locks.
/// On POSIX systems there are no mandatory file locks, so retry is skipped entirely.
///
/// Write/create operations (<see cref="Open(string, FileMode, FileAccess, FileShare)"/>
/// and its overload) do NOT retry. Creating or opening a file for exclusive
/// write is either an atomic success or a permanent conflict that retrying
/// cannot resolve. In particular, write-lock acquisition must fail fast so
/// that concurrent writer contention is diagnosed immediately.
/// </remarks>
internal static class FileOpenRetry
{
    // Windows: transient Defender scan locks need a brief retry window.
    // POSIX: no mandatory file locking; error classification skips retry and sleep.
    private const int TransientMaxRetries = 5;
    private static readonly int TransientRetryDelayMs = 200;

    /// <summary>
    /// Opens a file for reading with <see cref="FileShare.Read"/>,
    /// retrying on transient locks.
    /// </summary>
    internal static Stream OpenRead(string path)
    {
        int retries = TransientMaxRetries;
        while (true)
        {
            try
            {
                var observer = FileOperationInterception.Resolve(path);
                observer?.Before(FileOperation.Open, path);
                return FileOperationInterception.Wrap(observer, path, new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            catch (Exception ex) when (ShouldRetry(ex, ref retries))
            {
                DelayBeforeRetry("open");
            }
        }
    }

    /// <summary>
    /// Opens an immutable file for reading with read, write and delete sharing,
    /// retrying on transient locks. Write sharing lets the short-lived Windows
    /// durability handle coexist with mapped readers; outputs remain exclusive.
    /// </summary>
    internal static Stream OpenReadDelete(string path)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.FileReadOpen);
        int retries = TransientMaxRetries;
        while (true)
        {
            try
            {
                FileOperationInterception.Resolve(path)?.Before(FileOperation.Open, path);
                return new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Write | FileShare.Delete);
            }
            catch (Exception ex) when (ShouldRetry(ex, ref retries))
            {
                DelayBeforeRetry("open");
            }
        }
    }

    /// <summary>
    /// Reads the entire contents of a file as a UTF-8 string, opening with
    /// full sharing so that
    /// concurrent deletion (e.g. commit-policy pruning of old <c>segments_N</c>
    /// files) can proceed on Windows. Retries on transient locks and reports
    /// access denial as an <see cref="IOException"/> whose inner exception is
    /// the original <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    internal static string ReadAllText(string path)
    {
        try
        {
            using var fs = OpenReadDelete(path);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            return sr.ReadToEnd();
        }
        catch (UnauthorizedAccessException exception)
        {
            // Callers handle IOException; keep the cause so a denial is not mistaken for a sharing violation.
            throw new IOException($"Access to the file '{path}' was denied.", exception);
        }
    }

    /// <summary>Reads a whole file as bytes, with the sharing and access denial rules of <see cref="ReadAllText"/>.</summary>
    internal static byte[] ReadAllBytes(string path)
    {
        try
        {
            using var stream = OpenReadDelete(path);
            using var content = new MemoryStream();
            stream.CopyTo(content);
            return content.ToArray();
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException($"Access to the file '{path}' was denied.", exception);
        }
    }

    /// <summary>
    /// Opens a file with the specified mode, access, and share.
    /// Does NOT retry — retry is appropriate only for read, move, delete,
    /// and copy operations that may hit transient AV scan locks.
    /// Write/create and lock acquisition must fail fast.
    /// </summary>
    internal static Stream Open(string path, FileMode mode, FileAccess access, FileShare share)
    {
        var observer = FileOperationInterception.Resolve(path);
        observer?.Before(FileOperation.Open, path);
        var stream = OperatingSystem.IsBrowser() && share == FileShare.None
            ? BrowserExclusiveFileStream.Open(path, mode, access, share, 4096, FileOptions.None)
            : new FileStream(path, mode, access, share);
        RecordCreation(mode);
        return FileOperationInterception.Wrap(observer, path, stream);
    }

    /// <summary>
    /// Opens a file with the specified mode, access, share, buffer size, and options.
    /// Does NOT retry; see <see cref="Open(string, FileMode, FileAccess, FileShare)"/>.
    /// </summary>
    internal static Stream Open(string path, FileMode mode, FileAccess access, FileShare share,
        int bufferSize, FileOptions options)
    {
        var observer = FileOperationInterception.Resolve(path);
        observer?.Before(FileOperation.Open, path);
        var stream = OperatingSystem.IsBrowser() && share == FileShare.None
            ? BrowserExclusiveFileStream.Open(path, mode, access, share, bufferSize, options)
            : new FileStream(path, mode, access, share, bufferSize, options);
        RecordCreation(mode);
        return FileOperationInterception.Wrap(observer, path, stream);
    }

    /// <summary>
    /// Opens the file whose exclusive lock belongs to the one writer of an index, creating it if needed. Release it
    /// with <see cref="ReleaseWriteLock"/>.
    /// </summary>
    /// <exception cref="IOException">Another writer holds the lock.</exception>
    internal static Stream OpenWriteLock(string path)
    {
        // Each stale file means that a writer closed in the meantime, so this ends as soon as writers stop closing.
        for (int attempt = 0; attempt < 100; attempt++)
        {
            var observer = FileOperationInterception.Resolve(path);
            observer?.Before(FileOperation.Open, path);
            FileStream stream = OperatingSystem.IsBrowser()
                ? BrowserExclusiveFileStream.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 4096, FileOptions.None)
                : new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            if (OperatingSystem.IsWindows() || OperatingSystem.IsBrowser() || IsStillAt(path, stream))
                return FileOperationInterception.Wrap(observer, path, stream);
            stream.Dispose();
        }

        throw new IOException($"The lock file '{path}' was replaced each time it was opened.");
    }

    /// <summary>
    /// Releases a lock from <see cref="OpenWriteLock"/> and removes its file. A file that cannot be removed is left: it
    /// locks nothing by itself.
    /// </summary>
    internal static void ReleaseWriteLock(Stream writeLock, string path)
    {
        // Windows removes only a closed file, and only while nobody else has it open. Elsewhere the file goes first:
        // once the lock is released, the file at this path may be the lock of the next writer.
        if (OperatingSystem.IsWindows())
            writeLock.Dispose();
        try { Delete(path); }
        catch (Exception exception)
        {
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "write-lock file delete");
        }
        finally { writeLock.Dispose(); }
    }

    /// <summary>
    /// Whether an open file is still the one at its path. Outside Windows an open file can be removed, and locking it
    /// then locks nothing that another process would see. Two files are told apart by their modification time, which
    /// is set to one that no other file has.
    /// </summary>
    private static bool IsStillAt(string path, FileStream stream)
    {
        try
        {
            File.SetLastWriteTimeUtc(stream.SafeFileHandle, DateTime.UtcNow.AddTicks(-Random.Shared.NextInt64(TimeSpan.TicksPerHour))); // NOSONAR: S2245, tells files apart, not security.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Only the owner may set the time. A file left by another user still has its own.
        }

        return File.Exists(path) && File.GetLastWriteTimeUtc(path) == File.GetLastWriteTimeUtc(stream.SafeFileHandle);
    }

    /// <summary>
    /// Creates a committed index artefact whose successful close automatically registers the
    /// final written version for commit-time durability.
    /// </summary>
    internal static Stream CreateTrackedIndexFile(
        string path,
        int bufferSize = 4096,
        FileOptions options = FileOptions.None,
        long preallocationSize = 0)
    {
        var observer = FileOperationInterception.Resolve(path);
        observer?.Before(FileOperation.Open, path);
        var stream = new TrackedIndexFileStream(path, bufferSize, options, preallocationSize);
        Diagnostics.FileSystemDiagnostics.RecordFileCreated();
        return FileOperationInterception.Wrap(observer, path, stream);
    }

    /// <summary>Flushes a facade-created file stream through to durable storage.</summary>
    internal static void FlushToDisk(Stream stream)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.FileFlush);
        long startedAt = Diagnostics.FileSystemDiagnostics.StartSync();
        long fileStartedAt = Diagnostics.FileSystemDiagnostics.StartFileSync();
        bool succeeded = false;
        try
        {
            if (stream is IInterceptedFile intercepted)
                intercepted.FlushToDisk();
            else
                ((FileStream)stream).Flush(flushToDisk: true);
            succeeded = true;
        }
        finally
        {
            Diagnostics.FileSystemDiagnostics.RecordFileSync(fileStartedAt);
            Diagnostics.FileSystemDiagnostics.RecordSync(startedAt);
            Diagnostics.StoreTelemetry.RecordFilePersistence(succeeded, fileStartedAt);
        }
    }

    /// <summary>
    /// Deletes a file, retrying on transient locks.
    /// <see cref="FileNotFoundException"/> and <see cref="DirectoryNotFoundException"/> are swallowed
    /// so callers can use this for best-effort cleanup without pre-checking existence.
    /// </summary>
    internal static void Delete(string path)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.FileDelete);
        int retries = TransientMaxRetries;
        long startedAt = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                var observer = FileOperationInterception.Resolve(path);
                observer?.Before(FileOperation.Delete, path);
                File.Delete(path);
                DirtyFileTracker.Delete(path);
                FileOperationInterception.Complete(observer, FileOperation.Delete, path);
                Diagnostics.StoreTelemetry.RecordDelete("deleted", startedAt);
                return;
            }
            catch (Exception ex) when (ShouldRetry(ex, ref retries)) { DelayBeforeRetry("delete"); }
            catch (FileNotFoundException) { Diagnostics.StoreTelemetry.RecordDelete("missing", startedAt); return; }
            catch (DirectoryNotFoundException) { Diagnostics.StoreTelemetry.RecordDelete("missing", startedAt); return; }
            catch (Exception ex)
            {
                Diagnostics.StoreTelemetry.RecordDelete("failure", startedAt);
                Diagnostics.LeanCorpusActivitySource.TraceFileSystemFailure(
                    ex, "file.delete", path, null, TransientMaxRetries - retries, Stopwatch.GetElapsedTime(startedAt));
                throw;
            }
        }
    }

    /// <summary>
    /// Moves a file, retrying on transient locks.
    /// </summary>
    internal static DirtyFileTracker.DirtyFile Move(string sourcePath, string destPath, bool overwrite = false)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.FileMove);
        int retries = TransientMaxRetries;
        long startedAt = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                var observer = FileOperationInterception.Resolve(destPath);
                observer?.Before(FileOperation.Move, destPath);
                File.Move(sourcePath, destPath, overwrite);
                var moved = DirtyFileTracker.Move(sourcePath, destPath);
                FileOperationInterception.Complete(observer, FileOperation.Move, destPath, sourcePath);
                return moved;
            }
            catch (Exception ex) when (ShouldRetry(ex, ref retries)) { DelayBeforeRetry("move"); }
            catch (Exception ex)
            {
                Diagnostics.LeanCorpusActivitySource.TraceFileSystemFailure(
                    ex, "file.move", sourcePath, destPath, TransientMaxRetries - retries, Stopwatch.GetElapsedTime(startedAt));
                throw;
            }
        }
    }

    /// <summary>
    /// Moves a directory, retrying on transient locks.
    /// </summary>
    internal static void MoveDirectory(string sourcePath, string destPath)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.DirectoryMove);
        int retries = TransientMaxRetries;
        while (true)
        {
            try
            {
                var observer = FileOperationInterception.Resolve(destPath);
                observer?.Before(FileOperation.MoveDirectory, destPath);
                Directory.Move(sourcePath, destPath);
                FileOperationInterception.Complete(observer, FileOperation.MoveDirectory, destPath, sourcePath);
                return;
            }
            catch (Exception ex) when (ShouldRetry(ex, ref retries)) { DelayBeforeRetry("move_directory"); }
        }
    }

    /// <summary>
    /// Copies a file, retrying on transient locks.
    /// </summary>
    internal static void Copy(string sourcePath, string destPath, bool overwrite = false)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.FileCopy);
        int retries = TransientMaxRetries;
        while (true)
        {
            try
            {
                var observer = FileOperationInterception.Resolve(destPath);
                observer?.Before(FileOperation.Copy, destPath);
                File.Copy(sourcePath, destPath, overwrite);
                FileOperationInterception.Complete(observer, FileOperation.Copy, destPath, sourcePath);
                DirtyFileTracker.MarkWritten(destPath);
                return;
            }
            catch (Exception ex) when (ShouldRetry(ex, ref retries)) { DelayBeforeRetry("copy"); }
        }
    }

    /// <summary>Thin wrapper around File.Exists for centralised I/O.</summary>
    internal static bool FileExists(string path) => File.Exists(path);

    /// <summary>Returns filesystem attributes for path identity checks.</summary>
    internal static FileAttributes GetFileAttributes(string path) => File.GetAttributes(path);

    /// <summary>Resolves a directory reparse point to its final directory target when available.</summary>
    internal static string? ResolveDirectoryLinkTarget(string path)
    {
        var target = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true);
        return target is DirectoryInfo directory && directory.Exists
            ? directory.FullName
            : null;
    }

    /// <summary>Returns the length of a file in bytes.</summary>
    internal static long GetFileLength(string path) => new FileInfo(path).Length;

    /// <summary>Returns file metadata required by index inspection and backup operations.</summary>
    internal static FileMetadata GetFileMetadata(string path)
    {
        var info = new FileInfo(path);
        return new FileMetadata(info.Name, info.Extension, info.Length, info.LastWriteTimeUtc);
    }

    /// <summary>Creates a UTF-8 text reader over an existing stream.</summary>
    internal static TextReader OpenTextReader(Stream stream, Encoding encoding, bool leaveOpen = false) =>
        new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: leaveOpen);

    /// <summary>Creates a UTF-8 text writer over an existing stream.</summary>
    internal static TextWriter OpenTextWriter(Stream stream, Encoding encoding, bool leaveOpen = false) =>
        new StreamWriter(stream, encoding, leaveOpen: leaveOpen);

    /// <summary>Creates an auto-flushing text writer that appends to a file.</summary>
    internal static TextWriter OpenAppendText(string path)
    {
        var stream = Open(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        return new StreamWriter(stream) { AutoFlush = true };
    }

    /// <summary>Thin wrapper around Directory.CreateDirectory for centralised I/O.</summary>
    internal static void CreateDirectory(string path) => Directory.CreateDirectory(path);

    /// <summary>Thin wrapper around Directory.Exists for centralised I/O.</summary>
    internal static bool DirectoryExists(string path) => Directory.Exists(path);

    /// <summary>Whether a directory has no files or directories in it.</summary>
    internal static bool DirectoryIsEmpty(string path) => !Directory.EnumerateFileSystemEntries(path).Any();

    /// <summary>Returns the full path of a directory's parent, or null for a root.</summary>
    internal static string? GetParentDirectory(string path) => Directory.GetParent(path)?.FullName;

    /// <summary>
    /// Deletes a directory, retrying on transient locks.
    /// <see cref="DirectoryNotFoundException"/> is swallowed.
    /// </summary>
    internal static void DeleteDirectory(string path, bool recursive)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.DirectoryDelete);
        int retries = TransientMaxRetries;
        while (true)
        {
            try
            {
                var observer = FileOperationInterception.Resolve(path);
                observer?.Before(FileOperation.DeleteDirectory, path);
                Directory.Delete(path, recursive);
                DirtyFileTracker.ForgetDirectory(path);
                FileOperationInterception.Complete(observer, FileOperation.DeleteDirectory, path);
                return;
            }
            catch (Exception ex) when (ShouldRetry(ex, ref retries)) { DelayBeforeRetry("delete_directory"); }
            catch (DirectoryNotFoundException) { return; }
        }
    }

    /// <summary>Thin wrapper around Directory.EnumerateFiles for centralised I/O.</summary>
    internal static IEnumerable<string> EnumerateFiles(string path, string pattern) =>
        ObserveEnumeration(path, Directory.EnumerateFiles(path, pattern));

    /// <summary>Enumerates every file in a directory.</summary>
    internal static IEnumerable<string> EnumerateFiles(string path) => ObserveEnumeration(path, Directory.EnumerateFiles(path));

    private static IEnumerable<string> ObserveEnumeration(string path, IEnumerable<string> entries) =>
        FileOperationInterception.Resolve(path)?.Enumerate(path, entries) ?? entries;

    /// <summary>Enumerates every child directory in a directory.</summary>
    internal static IEnumerable<string> EnumerateDirectories(string path) => Directory.EnumerateDirectories(path);

    /// <summary>Enumerates all files and directories in a directory.</summary>
    internal static IEnumerable<string> EnumerateFileSystemEntries(string path) =>
        Directory.EnumerateFileSystemEntries(path);

    /// <summary>Thin wrapper around Directory.GetFiles for centralised I/O.</summary>
    internal static string[] GetFiles(string path, string pattern) => Observed(path, Directory.GetFiles(path, pattern));

    /// <summary>Returns every file in a directory.</summary>
    internal static string[] GetFiles(string path) => Observed(path, Directory.GetFiles(path));

    private static string[] Observed(string path, string[] files)
        => FileOperationInterception.Resolve(path) is { } observer ? [.. observer.Enumerate(path, files)] : files;

    /// <summary>
    /// Reads lines from a text file with retry on open, using
    /// <see cref="FileShare.Read"/> and <see cref="FileShare.Delete"/>.
    /// </summary>
    internal static IEnumerable<string> ReadLines(string path, Encoding encoding)
    {
        using var fs = OpenReadDelete(path);
        using var sr = new StreamReader(fs, encoding);
        string? line;
        while ((line = sr.ReadLine()) is not null)
            yield return line;
    }

    private static bool ShouldRetry(Exception exception, ref int retries)
    {
        if (retries <= 0 || !PlatformFileSystem.Current.IsTransient(exception))
            return false;
        retries--;
        return true;
    }

    /// <param name="operation">A bounded operation name for telemetry, such as <c>open</c> or <c>move</c>.</param>
    private static void DelayBeforeRetry(string operation)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.Retry);
        measurement?.SetTag(Diagnostics.FileSystemMeasurement.RetryDelayTag, TransientRetryDelayMs);
        Diagnostics.FileSystemDiagnostics.RecordRetry(operation, TransientRetryDelayMs);
        Thread.Sleep(TransientRetryDelayMs);
    }

    private static void RecordCreation(FileMode mode)
    {
        if (mode is FileMode.Create or FileMode.CreateNew)
            Diagnostics.FileSystemDiagnostics.RecordFileCreated();
    }

    /// <summary>
    /// Emulates exclusive <see cref="FileShare.None"/> ownership in a browser. The browser runtime's
    /// virtual filesystem accepts every advisory lock, so two owners in the same runtime would otherwise
    /// both open <c>write.lock</c>. Exclusive opens of one path conflict until the owning stream closes.
    /// The registry is per runtime; it does not provide cross-tab or persistent locking.
    /// </summary>
    private sealed class BrowserExclusiveFileStream : FileStream
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> s_owners =
            new(StringComparer.Ordinal);
        private readonly object _reservation;
        private readonly string _key;
        private int _released;

        private BrowserExclusiveFileStream(object reservation, string key, string path, FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options)
            : base(path, mode, access, share, bufferSize, options)
        {
            _key = key;
            _reservation = reservation;
        }

        internal static BrowserExclusiveFileStream Open(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options)
        {
            string key = Path.GetFullPath(path);
            var reservation = new object();
            if (!s_owners.TryAdd(key, reservation))
                throw new IOException($"The file '{path}' is already open for exclusive access in this browser runtime.");
            try
            {
                return new BrowserExclusiveFileStream(reservation, key, path, mode, access, share, bufferSize, options);
            }
            catch
            {
                s_owners.TryRemove(new KeyValuePair<string, object>(key, reservation));
                throw;
            }
        }

        protected override void Dispose(bool disposing)
        {
            try { base.Dispose(disposing); }
            finally
            {
                if (_key is not null && Interlocked.Exchange(ref _released, 1) == 0)
                    s_owners.TryRemove(new KeyValuePair<string, object>(_key, _reservation));
            }
        }
    }

    private sealed class TrackedIndexFileStream : FileStream
    {
        private readonly string _path;
        private int _registered;

        internal TrackedIndexFileStream(string path, int bufferSize, FileOptions options, long preallocationSize)
            : base(path, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = bufferSize,
                Options = options,
                PreallocationSize = preallocationSize
            })
        {
            _path = path;
        }

        protected override void Dispose(bool disposing)
        {
            long bytes = disposing && Diagnostics.FileSystemMeasurement.Source.HasListeners() &&
                Volatile.Read(ref _registered) == 0 ? Length : 0;
            base.Dispose(disposing);
            if (disposing && Interlocked.Exchange(ref _registered, 1) == 0)
            {
                Diagnostics.FileSystemMeasurement.Record(Diagnostics.FileSystemMeasurement.FileWritten, bytes);
                DirtyFileTracker.MarkWritten(_path);
            }
        }
    }
}

/// <summary>Immutable file metadata exposed without leaking <see cref="FileInfo"/> outside Store.</summary>
internal readonly record struct FileMetadata(
    string Name,
    string Extension,
    long Length,
    DateTime LastWriteTimeUtc);
