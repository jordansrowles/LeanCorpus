using System.Runtime.ExceptionServices;

namespace Rowles.LeanCorpus.Store;

/// <summary>
/// Primary directory implementation using memory-mapped files for reads
/// and buffered file streams for writes. In browser WebAssembly the runtime filesystem
/// is volatile and does not persist across page reloads.
/// </summary>
public sealed class MMapDirectory : LeanDirectory, IDisposable
{
    private readonly List<WeakReference<IndexInput>> _trackedInputs = [];
    private readonly Lock _trackLock = new();
    private readonly FileLifetimeRegistry.DirectoryState _fileLifetimes;
    private readonly OperationDrain _operations = new();
    private int _directoryRegistrationReleaseAttempted;
    private int _directoryRegistrationReleased;
    private ExceptionDispatchInfo? _directoryRegistrationReleaseFailure;
    private volatile bool _disposed;

    /// <inheritdoc/>
    public override string DirectoryPath { get; }

    /// <summary>
    /// Initialises a new <see cref="MMapDirectory"/> backed by the given file system path.
    /// Creates the directory if it does not already exist.
    /// </summary>
    /// <param name="path">The file system path for the index directory. Must not be null.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="path"/> is null.</exception>
    public MMapDirectory(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        DirectoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        Directory.CreateDirectory(DirectoryPath);
        _fileLifetimes = FileLifetimeRegistry.RegisterDirectory(DirectoryPath);
    }

    /// <inheritdoc/>
    public override IndexOutput CreateOutput(string fileName)
    {
        using var operation = _operations.Enter(this);
        ObjectDisposedException.ThrowIf(_disposed, this);
        fileName = ValidateFileName(fileName);
        _fileLifetimes.PrepareForWrite(fileName);
        var filePath = Path.Combine(DirectoryPath, fileName);
        return new IndexOutput(filePath);
    }

    /// <inheritdoc/>
    public override IndexInput OpenInput(string fileName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        fileName = ValidateFileName(fileName);
        return OpenInputCore(fileName, offset: 0, length: null);
    }

    /// <summary>Opens a bounded member range from a physical directory file.</summary>
    internal IndexInput OpenInputSlice(string fileName, long offset, long length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        fileName = ValidateFileName(fileName);
        return OpenInputCore(fileName, offset, length);
    }

    private IndexInput OpenInputCore(string fileName, long offset, long? length)
    {
        using var operation = _operations.Enter(this);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var lease = _fileLifetimes.Acquire(fileName);
        try
        {
            var input = new IndexInput(Path.Combine(DirectoryPath, fileName), offset, length, lease);
            TrackInput(input);
            return input;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public override void DeleteFile(string fileName)
    {
        using var operation = _operations.Enter(this);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _fileLifetimes.Delete(ValidateFileName(fileName));
    }

    /// <inheritdoc/>
    public override bool FileExists(string fileName)
    {
        var filePath = Path.Combine(DirectoryPath, ValidateFileName(fileName));
        return File.Exists(filePath);
    }

    /// <inheritdoc/>
    public override string[] ListAll()
    {
        return Directory.GetFiles(DirectoryPath)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .ToArray()!;
    }

    /// <summary>Resolves an existing index path without creating a directory.</summary>
    internal static string ResolveExistingDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        if (!Directory.Exists(fullPath))
            throw new ArgumentException($"Index path '{fullPath}' does not exist.", nameof(directoryPath));
        return fullPath;
    }

    /// <summary>Gets physical file count and bytes under the directory operation lifetime.</summary>
    internal (int Count, long Bytes) GetPhysicalFileStatistics()
    {
        using var operation = _operations.Enter(this);
        ObjectDisposedException.ThrowIf(_disposed, this);
        int count = 0;
        long bytes = 0;
        foreach (string path in Directory.EnumerateFiles(DirectoryPath, "*", SearchOption.TopDirectoryOnly))
        {
            count++;
            bytes = checked(bytes + new FileInfo(path).Length);
        }
        return (count, bytes);
    }

    /// <summary>
    /// Disposes this directory. Disposal waits for active reader and retained input
    /// operations, then closes every tracked <see cref="IndexInput"/>.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        OperationDrain.DisposalAttempt? attempt = _operations.BeginDisposeAndWaitForCompletion();
        if (attempt is null)
            return;

        try
        {
            List<Exception>? failures = null;
            lock (_trackLock)
            {
                foreach (var weakRef in _trackedInputs)
                {
                    if (!weakRef.TryGetTarget(out var input))
                        continue;

                    try
                    {
                        input.Dispose();
                    }
                    catch (Exception exception)
                    {
                        (failures ??= []).Add(exception);
                    }
                }

                _trackedInputs.RemoveAll(reference => !reference.TryGetTarget(out var input) || input.ResourcesReleased);
                if (_trackedInputs.Count > 0 && failures is null)
                    (failures ??= []).Add(new InvalidOperationException("Tracked mapped inputs remain after disposal completed."));
                if (failures is null)
                    System.Diagnostics.Debug.Assert(_trackedInputs.Count == 0, "Successful input disposal must release every tracked mapping.");
            }

            if (failures is { Count: 1 })
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures is { Count: > 1 })
                ExceptionDispatchInfo.Capture(new AggregateException("One or more mapped inputs failed to close.", failures)).Throw();

            ReleaseDirectoryRegistration();
            _operations.CompleteDisposalSuccessfully(attempt);
        }
        catch (Exception exception)
        {
            _operations.CompleteDisposalWithFailure(attempt, exception);
            ExceptionDispatchInfo.Capture(exception).Throw();
        }
    }

    internal (int Inputs, int MappedViews) GetOwnedResourceSnapshot()
    {
        lock (_trackLock)
        {
            int inputs = 0, views = 0;
            HashSet<object>? seen = OperatingSystem.IsBrowser() ? [] : null;
            foreach (var reference in _trackedInputs)
            {
                if (reference.TryGetTarget(out var input) && !input.ResourcesReleased)
                {
                    inputs++;
                    if (input.CountMappedView(seen)) views++;
                }
            }
            return (inputs, views);
        }
    }

    /// <summary>
    /// Captures a point-in-time view of this directory's Store state: inputs opened through it, the
    /// mappings and shared slices they hold, and the directory's file leases and pending deletes
    /// (ADR055). Each part is copied under its own lock with no filesystem work; the result is
    /// observational and may be slightly inconsistent while other threads open and close inputs.
    /// </summary>
    /// <param name="options">What to include. File names and paths are omitted by default.</param>
    public Diagnostics.StoreDiagnosticSnapshot CaptureDiagnostics(Diagnostics.StoreSnapshotOptions? options = null)
    {
        options ??= Diagnostics.StoreSnapshotOptions.Default;
        using var operation = _operations.Enter(this);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var inputs = new List<IndexInputDiagnosticState>();
        HashSet<object>? seen = OperatingSystem.IsBrowser() ? [] : null;
        lock (_trackLock)
        {
            foreach (var reference in _trackedInputs)
            {
                if (reference.TryGetTarget(out var input))
                {
                    var state = input.GetDiagnosticState(seen);
                    if (!state.Released)
                        inputs.Add(state);
                }
            }
        }

        var registry = _fileLifetimes.GetDiagnostics(registeredStates: 0);
        var entries = options.IncludeFiles ? _fileLifetimes.CaptureEntries() : null;
        var retries = Diagnostics.FileSystemDiagnostics.GetRetrySnapshot();

        int mappings = 0, sharedSlices = 0, operations = 0;
        long mappedBytes = 0;
        foreach (var input in inputs)
        {
            if (input.MappedBytes > 0)
                mappings++;
            mappedBytes += input.MappedBytes;
            sharedSlices += input.SharedSlices;
            operations += input.ActiveOperations;
        }

        return new Diagnostics.StoreDiagnosticSnapshot
        {
            CapturedAt = DateTimeOffset.UtcNow,
            DirectoryImplementation = nameof(MMapDirectory),
            DirectoryPath = options.IncludePaths ? DirectoryPath : null,
            OpenInputs = inputs.Count,
            ActiveMappings = mappings,
            MappedBytes = mappedBytes,
            SharedSlices = sharedSlices,
            ActiveOperationLeases = operations,
            FileLeases = registry.FileLeases,
            PendingDeletes = registry.PendingDeletes,
            TrackedFiles = registry.TrackedFiles,
            PendingFinaliserCallbacks = registry.PendingFinaliserCallbacks,
            DirectoryPersistence = _fileLifetimes.ObservedDirectoryPersistence switch
            {
                1 => Diagnostics.DirectoryPersistenceCapability.Supported,
                2 => Diagnostics.DirectoryPersistenceCapability.Unsupported,
                _ => Diagnostics.DirectoryPersistenceCapability.Unknown,
            },
            ProcessRetryCount = retries.Count,
            ProcessRetryDelay = TimeSpan.FromMilliseconds(retries.DelayMilliseconds),
            Files = entries is null ? [] : GroupFiles(inputs, entries),
        };
    }

    /// <summary>
    /// Groups inputs by the physical file they map, so a compound container's shared member slices
    /// appear under its one mapping, and joins each file's lease and pending-delete state.
    /// </summary>
    private static Diagnostics.StoreFileDiagnostics[] GroupFiles(
        List<IndexInputDiagnosticState> inputs,
        FileLifetimeEntry[] entries)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var files = new Dictionary<string, (int Leases, bool DeletePending, int Owners, int Slices, int Operations, long Bytes)>(comparer);
        foreach (var entry in entries)
            files[Path.GetFileName(entry.FilePath)] = (entry.Leases, entry.DeletePending, 0, 0, 0, 0);

        foreach (var input in inputs)
        {
            if (input.FilePath is null)
                continue;
            string name = Path.GetFileName(input.FilePath);
            var current = files.GetValueOrDefault(name);
            files[name] = current with
            {
                Owners = current.Owners + 1,
                Slices = current.Slices + input.SharedSlices,
                Operations = current.Operations + input.ActiveOperations,
                Bytes = current.Bytes + input.MappedBytes,
            };
        }

        return files
            .OrderBy(static file => file.Key, StringComparer.Ordinal)
            .Select(static file => new Diagnostics.StoreFileDiagnostics(
                file.Key,
                file.Key.EndsWith(".cfs", StringComparison.OrdinalIgnoreCase),
                file.Value.Leases,
                file.Value.DeletePending,
                file.Value.Owners,
                file.Value.Slices,
                file.Value.Operations,
                file.Value.Bytes))
            .ToArray();
    }

    // Directory-wide file references can include independent embedded readers.
    internal (int FileLeases, int PendingDeletes) GetFileResourceSnapshot() => _fileLifetimes.GetResourceSnapshot();
    internal void CompletePendingDeletes() => _fileLifetimes.CompletePendingDeletes();
    internal FileLifetimeRegistry.DirectoryState FileLifetimeStateForTesting => _fileLifetimes;
    internal CheckedFileRecord CheckedFiles => _fileLifetimes.CheckedFiles;

    internal LifetimeLease AcquireOperationLease() => _operations.Acquire(this);

    private void TrackInput(IndexInput input)
    {
        lock (_trackLock)
        {
            // Prune dead references opportunistically to keep the list from growing unbounded.
            if (_trackedInputs.Count > 0 && _trackedInputs.Count % 64 == 0)
                _trackedInputs.RemoveAll(r => !r.TryGetTarget(out _));

            _trackedInputs.Add(new WeakReference<IndexInput>(input, trackResurrection: true));
        }
    }

    internal FileSnapshotLease AcquireSnapshot(IReadOnlyCollection<string> fileNames)
    {
        using var operation = _operations.Enter(this);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _fileLifetimes.AcquireSnapshot(fileNames);
    }

    internal FileSnapshotLease AcquireSnapshot(
        Func<string, bool> includeFile,
        out string[] inventory)
    {
        using var operation = _operations.Enter(this);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _fileLifetimes.AcquireSnapshot(includeFile, out inventory);
    }

    private void ReleaseDirectoryRegistration()
    {
        if (Volatile.Read(ref _directoryRegistrationReleased) != 0)
            return;

        if (Interlocked.CompareExchange(ref _directoryRegistrationReleaseAttempted, 1, 0) == 0)
        {
            try
            {
                FileLifetimeRegistry.ReleaseDirectory(_fileLifetimes);
                Volatile.Write(ref _directoryRegistrationReleased, 1);
                return;
            }
            catch (Exception exception)
            {
                _directoryRegistrationReleaseFailure = ExceptionDispatchInfo.Capture(exception);
                _directoryRegistrationReleaseFailure.Throw();
                return;
            }
        }

        _directoryRegistrationReleaseFailure!.Throw();
    }

    private static string ValidateFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        if (Path.IsPathRooted(fileName) || fileName != Path.GetFileName(fileName))
            throw new ArgumentException("File name must not contain path components.", nameof(fileName));

        // Cross-platform: Path.GetFileName on POSIX treats backslash as a
        // regular character, so "..\\..\\foo" passes the check above. Reject
        // every separator and every traversal segment explicitly.
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(".."))
            throw new ArgumentException("File name must not contain path separators or traversal segments.", nameof(fileName));

        // Colon creates alternate data streams on Windows (e.g. "foo:bar"
        // writes to an ADS on file "foo" rather than creating "foo:bar").
        if (fileName.Contains(':'))
            throw new ArgumentException("File name must not contain a colon.", nameof(fileName));

        foreach (var c in fileName)
        {
            if (char.IsControl(c))
                throw new ArgumentException("File name must not contain control characters.", nameof(fileName));
        }

        return fileName;
    }
}
