using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index;

/// <summary>
/// Checks the contents of a searcher's files on one background thread after it has opened (ADR066).
/// The owner must hold a snapshot lease on the files until <see cref="Dispose"/> returns.
/// </summary>
internal sealed class FileContentChecker : IDisposable
{
    private readonly MMapDirectory _directory;
    private readonly SegmentDescriptor[] _segments;
    private readonly CodecCatalog _catalog;
    private readonly long _bytesPerSecond;
    private readonly Action<DamagedFile, bool> _damaged;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Thread _thread;
    [ThreadStatic] private static bool t_isCheckThread;
    private int _disposed;

    /// <param name="directory">The index directory.</param>
    /// <param name="segments">The segments to check.</param>
    /// <param name="catalog">The codec catalogue.</param>
    /// <param name="bytesPerSecond">The speed limit, or zero for none.</param>
    /// <param name="damaged">Called for each damaged file, with whether this check is the first to find it.</param>
    internal FileContentChecker(
        MMapDirectory directory,
        SegmentDescriptor[] segments,
        CodecCatalog catalog,
        long bytesPerSecond,
        Action<DamagedFile, bool> damaged)
    {
        _directory = directory;
        _segments = segments;
        _catalog = catalog;
        _bytesPerSecond = bytesPerSecond;
        _damaged = damaged;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "LeanCorpus file check",
            Priority = ThreadPriority.BelowNormal
        };
    }

    /// <summary>Whether the calling thread is one that checks files, as it is in a damage callback.</summary>
    internal static bool IsCheckThread => t_isCheckThread;

    // The check outlives the call that opened the searcher, so it must not keep that call's context.
    internal void Start() => _thread.UnsafeStart();

    /// <summary>Waits for the check to finish. Used by tests.</summary>
    internal bool Wait(TimeSpan timeout) => _thread.Join(timeout);

    /// <summary>Stops the check at its next step and waits for the thread to end.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _cancellation.Cancel();
        // A damage callback may dispose the searcher from this thread.
        if (Thread.CurrentThread != _thread)
            _thread.Join();
        _cancellation.Dispose();
    }

    private void Run()
    {
        t_isCheckThread = true;
        var token = _cancellation.Token;
        var record = _directory.CheckedFiles;
        bool entered = false;
        try
        {
            record.ReadGate.Wait(token);
            entered = true;
            using var activity = LeanCorpusActivitySource.Source.StartActivity(LeanCorpusActivitySource.FileCheck);
            record.Prune(_directory.ListAll());
            var pacer = new FileReadPacer(_bytesPerSecond, token);
            foreach (var (segment, fileName) in FilesInOrder())
            {
                token.ThrowIfCancellationRequested();
                Check(record, segment, fileName, pacer);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            // The searcher or its directory closed. The next searcher checks what is left.
        }
        catch (Exception exception)
        {
            // An exception must never leave a background thread: it would end the process.
            LeanCorpusActivitySource.TraceSwallowed(exception, "background file check");
        }
        finally
        {
            if (entered)
                record.ReadGate.Release();
        }
    }

    /// <summary>Every search needs the term dictionaries, so they go first.</summary>
    private IEnumerable<(SegmentDescriptor Segment, string FileName)> FilesInOrder()
        => _segments
            .SelectMany(segment => PhysicalFiles(_directory, segment, _catalog).Select(fileName => (segment, fileName)))
            .OrderBy(static file => file.fileName.EndsWith(".dic", StringComparison.Ordinal) ? 0 : 1);

    private void Check(CheckedFileRecord record, SegmentDescriptor segment, string fileName, FileReadPacer pacer)
    {
        try
        {
            var stamp = FileStamp.Of(Path.Combine(_directory.DirectoryPath, fileName));
            bool firstFound = false;
            if (!record.TryGet(fileName, stamp, out string? damage))
            {
                damage = FindDamage(_directory, segment, fileName, _catalog, pacer);
                if (damage is null)
                {
                    record.RecordValid(fileName, stamp);
                }
                else
                {
                    record.RecordDamaged(fileName, stamp, damage);
                    firstFound = true;
                }

                LeanCorpusMaintenanceMetrics.RecordFileCheck(damage is null ? "valid" : "damaged");
            }

            if (damage is not null)
                _damaged(new DamagedFile(_directory.DirectoryPath, segment.SegmentId, fileName, damage), firstFound);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Failing to read a file says nothing about its contents, so the next searcher tries again.
            LeanCorpusMaintenanceMetrics.RecordFileCheck("unreadable");
            LeanCorpusActivitySource.TraceSwallowed(exception, "background file check read");
        }
    }

    /// <summary>Checks every file of a segment and refuses the first damaged one.</summary>
    /// <exception cref="InvalidDataException">A file's contents do not match its checksum.</exception>
    internal static void EnsureUndamaged(
        MMapDirectory directory,
        SegmentDescriptor segment,
        CodecCatalog catalog,
        CancellationToken cancellationToken)
    {
        var pacer = new FileReadPacer(bytesPerSecond: 0, cancellationToken);
        foreach (string fileName in PhysicalFiles(directory, segment, catalog))
        {
            if (FindDamage(directory, segment, fileName, catalog, pacer) is { } damage)
                throw new InvalidDataException($"Index file '{fileName}' is damaged: {damage}");
        }
    }

    /// <summary>
    /// Refuses to merge a segment that has a damaged file, because the merge would write what is left of it with a new
    /// checksum. A file that was written or checked here and has not changed since is not read again.
    /// </summary>
    /// <exception cref="InvalidDataException">A file's contents do not match its checksum.</exception>
    internal static void EnsureMergeable(MMapDirectory directory, SegmentDescriptor segment, CodecCatalog catalog, CancellationToken cancellationToken)
    {
        var pacer = new FileReadPacer(bytesPerSecond: 0, cancellationToken);
        foreach (string fileName in PhysicalFiles(directory, segment, catalog))
        {
            var stamp = FileStamp.Of(Path.Combine(directory.DirectoryPath, fileName));
            if (DirtyFileTracker.TryGetWrittenStamp(directory.DirectoryPath, fileName, out FileStamp written) && written == stamp)
                continue;
            if (!directory.CheckedFiles.TryGet(fileName, stamp, out string? damage))
            {
                damage = FindDamage(directory, segment, fileName, catalog, pacer);
                if (damage is null)
                    directory.CheckedFiles.RecordValid(fileName, stamp);
                else
                    directory.CheckedFiles.RecordDamaged(fileName, stamp, damage);
            }

            if (damage is not null)
                throw new InvalidDataException($"Index file '{fileName}' is damaged and cannot be merged: {damage}");
        }
    }

    private static IEnumerable<string> PhysicalFiles(MMapDirectory directory, SegmentDescriptor segment, CodecCatalog catalog)
    {
        using var files = new LooseSegmentFileSource(directory, segment.SegmentId);
        return files.EnumerateFiles()
            .Where(name => IsContainer(segment, name) || IsChecked(segment, name, catalog, out _))
            .ToArray();
    }

    private static bool IsContainer(SegmentDescriptor segment, string fileName)
        => segment.IsCompoundFile && fileName.Equals(segment.SegmentId + ".cfs", StringComparison.Ordinal);

    private static bool IsChecked(
        SegmentDescriptor segment,
        string fileName,
        CodecCatalog catalog,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CodecFileDescriptor? descriptor)
        => catalog.TryMatchFile(fileName, out descriptor)
            && descriptor?.CurrentFormatVersion is not null
            && !SegmentFileSet.IsUnselectedGenerationFile(segment.SegmentId, fileName, segment.DelGeneration, catalog);

    /// <summary>Returns what is wrong with a file's contents, or null when they are sound.</summary>
    private static string? FindDamage(
        MMapDirectory directory,
        SegmentDescriptor segment,
        string fileName,
        CodecCatalog catalog,
        FileReadPacer pacer)
    {
        try
        {
            if (!IsContainer(segment, fileName))
            {
                if (IsChecked(segment, fileName, catalog, out var descriptor))
                    CheckFile(segment, fileName, directory.OpenInput(fileName), descriptor, pacer);
                return null;
            }

            using var compound = CompoundFileReader.Open(directory, fileName);
            foreach (string member in compound.FileNames)
            {
                if (!IsChecked(segment, member, catalog, out var descriptor))
                    continue;
                try { CheckFile(segment, member, compound.OpenInput(directory, member), descriptor, pacer); }
                catch (Exception exception) when (IsDamage(exception)) { return $"{member}: {exception.Message}"; }
            }

            return null;
        }
        catch (Exception exception) when (IsDamage(exception))
        {
            return exception.Message;
        }
    }

    /// <summary>Checks a file's version number, which its checksum does not cover, and its contents. Disposes the input.</summary>
    private static void CheckFile(SegmentDescriptor segment, string fileName, IndexInput input, CodecFileDescriptor descriptor, FileReadPacer pacer)
    {
        using var inputLifetime = input;
        if (SegmentFormatVersions.FindMismatch(segment, fileName, input) is { } mismatch)
            throw new InvalidDataException(mismatch);
        IndexRecovery.CheckContents(input, descriptor, segment.DocCount, pacer);
    }

    private static bool IsDamage(Exception exception)
        => exception is CodecFileException or InvalidDataException or EndOfStreamException;
}
