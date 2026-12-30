using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;

namespace Rowles.LeanCorpus.Store;

/// <summary>
/// Readable input over a memory-mapped file. Maintains a position cursor
/// and uses <see cref="Unsafe.ReadUnaligned{T}(ref readonly byte)"/> for primitive reads.
/// Acquired pointer is held for the lifetime of the accessor to avoid
/// repeated acquire/release overhead.
/// </summary>
public sealed unsafe partial class IndexInput : IDisposable // NOSONAR: S6640, reads mapped memory in place, without a copy.
{
    /// <summary>Full path of the file backing this input. Internal for deferred-deletion tracking.</summary>
    internal string? FilePath => _filePath;

    private readonly string? _filePath;
    private readonly long _fileOffset;
    private readonly OperationDrain _operations = new();
    private readonly FileLease? _fileLease;

    // Trace identity is a value; retaining it never retains the opening activity or reader.
    private readonly System.Diagnostics.ActivityContext _measurementContext;
    private readonly SharedMemoryMappedFile? _mmf;
    private readonly MemoryMappedViewAccessor? _accessor;
    private readonly IndexInputLifetimeLease? _ownerLease;
    private readonly IndexInput? _sharedMappingOwner;
    private readonly object _mappingIdentity;
    private readonly long _length;

    // Bytes covered by the owned view, for the mapped-bytes gauge; zero when no mapping is owned.
    private readonly long _mappedViewBytes;

    // Shared slices currently open over this mapping owner, for Store snapshots.
    private int _activeSharedSlices;
    private long _position;
    private volatile bool _disposed;
    private int _resourcesReleased;
    private int _pointerReleased;
    private int _accessorDisposed;
    private int _memoryMappedFileDisposed;
    private int _ownerLeaseReleased;
    private int _fileLeaseReleased;
    private byte* _ptr;
    private readonly bool _browserView;
    private BrowserCompoundMapping? _browserMapping;

    /// <summary>
    /// Opens a file at <paramref name="filePath"/> as a memory-mapped read-only input.
    /// Acquires a native pointer for the lifetime of this instance.
    /// </summary>
    /// <param name="filePath">The full path of the file to open.</param>
    public IndexInput(string filePath)
        : this(filePath, 0, length: null)
    {
    }

    /// <summary>
    /// Opens a bounded byte range from a file as a memory-mapped input. The physical file
    /// path is retained for lifetime tracking while positions remain relative to the range.
    /// </summary>
    /// <param name="filePath">The full path of the file to open.</param>
    /// <param name="offset">The first byte in the file included in the input.</param>
    /// <param name="length">The number of bytes included in the input.</param>
    /// <param name="fileLease">The deferred-deletion lease owned by this mapped input.</param>
    internal IndexInput(string filePath, long offset, long? length, FileLease? fileLease = null)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset));

        _filePath = filePath;
        _fileLease = fileLease;
        _fileOffset = offset;
        _mappingIdentity = new object();
        _measurementContext = Diagnostics.FileSystemMeasurement.CaptureContext();
        Diagnostics.FileSystemDiagnostics.RecordIndexInputOpen();
        long fileLength = new FileInfo(filePath).Length;
        if (offset > fileLength)
            throw new ArgumentOutOfRangeException(nameof(offset), "The input offset is outside the file.");

        _length = length ?? fileLength - offset;
        if (_length < 0 || _length > fileLength - offset)
            throw new ArgumentOutOfRangeException(nameof(length), "The input range is outside the file.");

        if (_length == 0)
        {
            // An empty file has no data to map. Reads will throw EndOfStream naturally.
            _mmf = null;
            _accessor = null;
            _ptr = null;
            Diagnostics.StoreTelemetry.RecordInputOpened(sharedSlice: false);
            return;
        }

        // Only immutable compound segments held under a directory lease can be shared.
        // The private mapping owner has no lease and follows the ordinary mmap path.
        if (OperatingSystem.IsBrowser() && fileLease is not null && filePath.EndsWith(".cfs", StringComparison.Ordinal))
        {
            _browserView = true;
            _browserMapping = BrowserCompoundMapping.Acquire(filePath, offset, _length);
            _ptr = _browserMapping.Owner._ptr;
            _mappingIdentity = _browserMapping.Owner.MappingIdentity;
            _mappedViewBytes = _browserMapping.Owner._mappedViewBytes;
            Diagnostics.StoreTelemetry.RecordInputOpened(sharedSlice: true);
            return;
        }

        // Open with FileShare.Delete so Windows allows File.Delete() while the mapping is
        // still active. Without this, the merge's CleanupSegmentFiles cannot delete old
        // segment files that are still mapped by a live IndexSearcher, causing orphan
        // files to accumulate on disk and fsync storms that stall the writer.
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.MmapOpen);
        _measurementContext = measurement?.Context ?? default;
        var fs = (FileStream)FileOpenRetry.OpenReadDelete(filePath);
        long mappingStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        // Once the file is open, a mapping failure is a resource or platform limit, not evidence
        // about the file's contents. Report it distinctly so recovery does not treat it as corruption.
        try
        {
            if (MappingFaultForTesting.Value?.Invoke(filePath) is { } fault)
                throw fault;
            _mmf = new SharedMemoryMappedFile(MemoryMappedFile.CreateFromFile(fs, null, 0,
                MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false));
        }
        catch (IOException exception)
        {
            fs.Dispose();
            throw new IndexInputMappingException(filePath, _length, exception);
        }
        Diagnostics.FileSystemDiagnostics.RecordMemoryMappedFileCreation();
        _accessor = CreateView(_mmf, filePath, offset, _length, out long pointerDelta);
        _mappedViewBytes = pointerDelta + _length;
        Diagnostics.StoreTelemetry.RecordMappingCreated(_mappedViewBytes, mappingStartedAt);
        _ptr = null;
        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref _ptr);
        _ptr += _accessor.PointerOffset + pointerDelta;
        Diagnostics.StoreTelemetry.RecordInputOpened(sharedSlice: false);
    }

    private static MemoryMappedViewAccessor CreateView(
        SharedMemoryMappedFile file, string filePath, long offset, long length, out long pointerDelta)
    {
        const long allocationGranularity = 64 * 1024;
        long viewOffset = offset - offset % allocationGranularity;
        pointerDelta = offset - viewOffset;
        try
        {
            var view = file.File.CreateViewAccessor(viewOffset, checked(pointerDelta + length), MemoryMappedFileAccess.Read);
            Diagnostics.FileSystemDiagnostics.RecordMemoryMappedViewCreation();
            return view;
        }
        catch (IOException exception)
        {
            throw new IndexInputMappingException(filePath, length, exception);
        }
    }

    /// <summary>
    /// Opens a range of a file that another input has open. The bytes are those of that same file, also when a new file
    /// has taken its name since. Each input can be disposed on its own.
    /// </summary>
    private IndexInput(SharedMemoryMappedFile? file, string filePath, long offset, long length)
    {
        _filePath = filePath;
        _fileOffset = offset;
        _length = length;
        _mappingIdentity = new object();
        _measurementContext = Diagnostics.FileSystemMeasurement.CaptureContext();
        Diagnostics.FileSystemDiagnostics.RecordIndexInputOpen();
        if (length == 0)
        {
            Diagnostics.StoreTelemetry.RecordInputOpened(sharedSlice: false);
            return;
        }

        long mappingStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        _accessor = CreateView(file!, filePath, offset, length, out long pointerDelta);
        file!.AddReference();
        _mmf = file;
        _mappedViewBytes = pointerDelta + length;
        Diagnostics.StoreTelemetry.RecordMappingCreated(_mappedViewBytes, mappingStartedAt);
        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref _ptr);
        _ptr += _accessor.PointerOffset + pointerDelta;
        Diagnostics.StoreTelemetry.RecordInputOpened(sharedSlice: false);
    }

    private IndexInput(
        IndexInput owner,
        IndexInput sharedMappingOwner,
        long offset,
        long length,
        IndexInputLifetimeLease ownerLease)
    {
        _filePath = owner._filePath;
        _fileOffset = checked(owner._fileOffset + offset);
        _length = length;
        _ptr = owner._ptr + offset;
        _ownerLease = ownerLease;
        _sharedMappingOwner = sharedMappingOwner;
        _measurementContext = owner._measurementContext;
        _mappingIdentity = owner._mappingIdentity;
        Diagnostics.FileSystemDiagnostics.RecordIndexInputOpen();
        Diagnostics.StoreTelemetry.RecordInputOpened(sharedSlice: true);
    }

    /// <summary>
    /// Test-only fault injection: when set for the current asynchronous flow, returns an exception
    /// to raise in place of creating the mapping for the given path, or <see langword="null"/>.
    /// </summary>
    internal static readonly AsyncLocal<Func<string, IOException?>?> MappingFaultForTesting = new();

    internal object MappingIdentity => _mappingIdentity;

    /// <summary>
    /// Reads this input's lifetime state for a Store snapshot. Only fields are read; no filesystem
    /// work happens, so it is safe under the directory's tracking lock.
    /// </summary>
    internal IndexInputDiagnosticState GetDiagnosticState(HashSet<object>? seen = null) => new(
        _filePath,
        _fileOffset,
        _length,
        CountMappedView(seen) ? _mappedViewBytes : 0,
        Volatile.Read(ref _activeSharedSlices),
        _operations.ActiveCount,
        ResourcesReleased);
    internal bool ResourcesReleased => Volatile.Read(ref _resourcesReleased) != 0;

    internal bool CountMappedView(HashSet<object>? seen) =>
        OwnsMappedView || (_browserMapping is not null && (seen is null || seen.Add(_mappingIdentity)));

    internal bool OwnsMappedView => _accessor is not null && Volatile.Read(ref _accessorDisposed) == 0;
    internal Action<IndexInputCleanupStage>? CleanupStageTestHook { get; set; }

    /// <summary>Total input length in bytes.</summary>
    public long Length => _length;

    /// <summary>Opens a separately owned input bounded to a range within this input.</summary>
    internal IndexInput OpenSlice(long offset, long length)
    {
        using var operation = EnterReadScope();
        if (offset < 0 || length < 0 || offset > _length || length > _length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "The input slice is outside the current input range.");

        if (_sharedMappingOwner is not null)
            return OpenSharedSliceCore(offset, length);
        long fileOffset = checked(_fileOffset + offset);
        return _mmf is not null || length == 0 ? new IndexInput(_mmf, _filePath!, fileOffset, length) : new IndexInput(_filePath!, fileOffset, length);
    }

    /// <summary>
    /// Opens a bounded child view over this mapping. The owner must enclose every child
    /// lifetime because disposing it waits synchronously for the child views to drain.
    /// </summary>
    internal IndexInput OpenSharedSlice(long offset, long length)
    {
        using var operation = EnterReadScope();
        if (offset < 0 || length < 0 || offset > _length || length > _length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "The input slice is outside the current input range.");

        return OpenSharedSliceCore(offset, length);
    }

    private IndexInput OpenSharedSliceCore(long offset, long length)
    {
        IndexInput mappingOwner = _sharedMappingOwner ?? this;
        var ownerLease = mappingOwner.AcquireLifetimeLease();
        try
        {
            var slice = new IndexInput(this, mappingOwner, offset, length, ownerLease);
            Interlocked.Increment(ref mappingOwner._activeSharedSlices);
            return slice;
        }
        catch
        {
            ownerLease.Dispose();
            throw;
        }
    }

    /// <summary>Base pointer for the memory-mapped region. Used for zero-copy reads.</summary>
    internal byte* BasePointer
    {
        get
        {
            ThrowIfDisposed();
            return _ptr;
        }
    }

    /// <summary>Current read position within the file.</summary>
    public long Position => _position;

    /// <summary>Moves the read cursor to the specified absolute byte offset.</summary>
    /// <param name="position">The byte offset to seek to.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Seek(long position)
    {
        using var operation = EnterReadScope();
        if (position < 0 || position > _length)
            ThrowInvalidSeekPosition();
        _position = position;
    }

    /// <summary>
    /// Acquires one operation scope for a decoder that performs several primitive reads.
    /// The session must remain local to the decoding operation and must not escape it.
    /// </summary>
    internal ReadSession BeginReadSession() => new(this);

    /// <summary>
    /// Hints the OS to prefetch the mapped region for sequential access.
    /// Uses PrefetchVirtualMemory on Windows and madvise(MADV_SEQUENTIAL) on Linux.
    /// Failures are silently ignored (advisory only).
    /// </summary>
    public void Prefetch()
    {
        using var operation = EnterReadScope();
        if (_length == 0 || _ptr == null) return;

        if (OperatingSystem.IsWindows())
            PrefetchWindows();
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            PrefetchPosix();
    }

    private void PrefetchWindows()
    {
        var handle = NativeMethods.GetCurrentProcess();
        if (handle == IntPtr.Zero) return;

        var entry = new NativeMethods.WIN32_MEMORY_RANGE_ENTRY
        {
            VirtualAddress = (nint)_ptr,
            NumberOfBytes = (nuint)_length
        };
        NativeMethods.PrefetchVirtualMemory(handle, 1, &entry, 0);
    }

    private void PrefetchPosix()
    {
        // MADV_SEQUENTIAL = 2 on Linux and macOS
        NativeMethods.madvise((nint)_ptr, (nuint)_length, 2);
    }

    /// <summary>Releases the memory-mapped file view and underlying file resources.</summary>
    public void Dispose()
    {
        _disposed = true;
        OperationDrain.DisposalAttempt? attempt = _operations.BeginDisposeAndWaitForCompletion();
        if (attempt is null)
        {
            GC.SuppressFinalize(this);
            return;
        }

        try
        {
            using (Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.InputDrain))
                ReleaseResources(fromFinaliser: false);
            _operations.CompleteDisposalSuccessfully(attempt);
            GC.SuppressFinalize(this);
        }
        catch (Exception exception)
        {
            _operations.CompleteDisposalWithFailure(attempt, exception);
            ExceptionDispatchInfo.Capture(exception).Throw();
        }
    }

    private void ReleaseResources(bool fromFinaliser)
    {
        using var finaliserMeasurement = fromFinaliser
            ? Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.InputFinaliserRelease, _measurementContext) : null;
        using var measurement = _mmf is null ? null : Diagnostics.FileSystemMeasurement.Start(
            fromFinaliser ? Diagnostics.FileSystemMeasurement.MmapFinaliserClose : Diagnostics.FileSystemMeasurement.MmapClose, _measurementContext);

        List<Exception>? failures = null;
        bool pointerReleased = _accessor is null || Volatile.Read(ref _pointerReleased) != 0;
        if (!pointerReleased)
        {
            try
            {
                CleanupStageTestHook?.Invoke(IndexInputCleanupStage.ReleasePointer);
                _accessor!.SafeMemoryMappedViewHandle.ReleasePointer();
                _ptr = null;
                Volatile.Write(ref _pointerReleased, 1);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        pointerReleased = _accessor is null || Volatile.Read(ref _pointerReleased) != 0;
        bool accessorDisposed = _accessor is null || Volatile.Read(ref _accessorDisposed) != 0;
        if (pointerReleased && !accessorDisposed)
        {
            try
            {
                CleanupStageTestHook?.Invoke(IndexInputCleanupStage.DisposeAccessor);
                _accessor!.Dispose();
                Volatile.Write(ref _accessorDisposed, 1);
                Diagnostics.StoreTelemetry.RecordMappingReleased(_mappedViewBytes);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        accessorDisposed = _accessor is null || Volatile.Read(ref _accessorDisposed) != 0;
        bool memoryMappedFileDisposed = _mmf is null || Volatile.Read(ref _memoryMappedFileDisposed) != 0;
        if (accessorDisposed && !memoryMappedFileDisposed)
        {
            try
            {
                CleanupStageTestHook?.Invoke(IndexInputCleanupStage.DisposeMemoryMappedFile);
                _mmf!.Dispose();
                Volatile.Write(ref _memoryMappedFileDisposed, 1);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        accessorDisposed = _accessor is null || Volatile.Read(ref _accessorDisposed) != 0;
        memoryMappedFileDisposed = _mmf is null || Volatile.Read(ref _memoryMappedFileDisposed) != 0;
        bool nativeResourcesReleased = pointerReleased && accessorDisposed && memoryMappedFileDisposed;
        if (nativeResourcesReleased)
            failures = ReleaseLeases(fromFinaliser, failures);

        bool ownerLeaseReleased = !_ownerLease.HasValue || Volatile.Read(ref _ownerLeaseReleased) != 0;
        bool fileLeaseReleased = _fileLease is null || Volatile.Read(ref _fileLeaseReleased) != 0;
        if (nativeResourcesReleased && ownerLeaseReleased && fileLeaseReleased &&
            Interlocked.Exchange(ref _resourcesReleased, 1) == 0)
        {
            if (_sharedMappingOwner is not null)
                Interlocked.Decrement(ref _sharedMappingOwner._activeSharedSlices);
            Diagnostics.StoreTelemetry.RecordInputReleased(sharedSlice: _sharedMappingOwner is not null || _browserView);
        }

        if (failures is { Count: 1 })
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is { Count: > 1 })
            throw new AggregateException("Mapped input cleanup failed at multiple stages.", failures);
    }

    private List<Exception>? ReleaseLeases(bool fromFinaliser, List<Exception>? failures)
    {
        if (_ownerLease.HasValue && Volatile.Read(ref _ownerLeaseReleased) == 0)
        {
            try
            {
                CleanupStageTestHook?.Invoke(IndexInputCleanupStage.ReleaseOwnerLease);
                _ownerLease.Value.Dispose();
                Volatile.Write(ref _ownerLeaseReleased, 1);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (_browserMapping is { } mapping)
        {
            mapping.Release();
            _browserMapping = null;
            _ptr = null;
        }

        if (_fileLease is not null && Volatile.Read(ref _fileLeaseReleased) == 0)
        {
            try
            {
                CleanupStageTestHook?.Invoke(IndexInputCleanupStage.ReleaseFileLease);
                if (fromFinaliser)
                    _fileLease.ReleaseFromFinaliser(_measurementContext);
                else
                    _fileLease.Dispose();
                Volatile.Write(ref _fileLeaseReleased, 1);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        return failures;
    }

    /// <summary>
    /// Finaliser that releases the native memory-mapped view pointer if <see cref="Dispose"/>
    /// was not called. This is a safety net; callers should always dispose explicitly.
    /// </summary>
    ~IndexInput()
    {
        OperationDrain.DisposalAttempt? attempt = null;
        try
        {
            attempt = _operations.BeginDisposeAndWaitForCompletion();
            if (attempt is null)
                return;

            _disposed = true;
            ReleaseResources(fromFinaliser: true);
            _operations.CompleteDisposalSuccessfully(attempt);
        }
        catch (Exception exception)
        {
            // A finaliser which joined another caller's attempt only observes its
            // outcome. It must not publish that failure as its own cleanup result.
            if (attempt is not null)
                _operations.CompleteDisposalWithFailure(attempt, exception);
        }
    }

    private ReadScope EnterReadScope() => new(this);

    internal IndexInputLifetimeLease AcquireLifetimeLease()
        => new(this, _operations.Acquire(this));

    private struct ReadScope : IDisposable
    {
        private OperationDrain.Scope _inputScope;

        internal ReadScope(IndexInput input) => _inputScope = input._operations.Enter(input);

        public void Dispose() => _inputScope.Dispose();
    }

    /// <summary>Scoped primitive reader backed by one input operation lease.</summary>
    internal ref struct ReadSession
    {
        private readonly IndexInput _input;
        private OperationDrain.Scope _scope;

        internal ReadSession(IndexInput input)
        {
            _input = input;
            _scope = input._operations.Enter(input);
            Diagnostics.FileSystemDiagnostics.RecordReadSession();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal byte ReadByte(ref long position)
        {
            _input.EnsureAvailable(position, sizeof(byte));
            return _input._ptr[position++];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int ReadInt32(ref long position)
        {
            _input.EnsureAvailable(position, sizeof(int));
            int value = Unsafe.ReadUnaligned<int>(_input._ptr + position);
            position += sizeof(int);
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal long ReadInt64(ref long position)
        {
            _input.EnsureAvailable(position, sizeof(long));
            long value = Unsafe.ReadUnaligned<long>(_input._ptr + position);
            position += sizeof(long);
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float ReadSingle(ref long position)
        {
            _input.EnsureAvailable(position, sizeof(float));
            float value = Unsafe.ReadUnaligned<float>(_input._ptr + position);
            position += sizeof(float);
            return value;
        }

        internal string ReadLengthPrefixedString(ref long position)
        {
            int byteLength = _input.Read7BitEncodedInt(ref position);
            if (byteLength == 0)
                return string.Empty;
            _input.EnsureAvailable(position, byteLength);
            var span = new ReadOnlySpan<byte>(_input._ptr + position, byteLength);
            position += byteLength;
            return System.Text.Encoding.UTF8.GetString(span);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int ReadVarInt(ref long position) => _input.ReadVarIntCore(ref position);

        internal long ReadVarInt64(ref long position) => _input.ReadVarInt64Core(ref position);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int ReadVarIntFast(ref long position) => _input.ReadVarIntFastCore(ref position);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<byte> BorrowSpan(int count, ref long position)
            => _input.BorrowSpan(count, ref position);

        public void Dispose() => _scope.Dispose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowEndOfStream()
        => throw new EndOfStreamException("Attempted to read beyond the end of the mapped file.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCursor(long position)
    {
        ThrowIfDisposed();
        if (position < 0)
            ThrowNegativePosition();
        if (position > _length)
            ThrowEndOfStream();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureAvailable(long position, long count)
    {
        ThrowIfDisposed();
        if (position < 0)
            ThrowNegativePosition();
        if (count < 0)
            ThrowNegativeCount();
        if (position > _length || count > _length - position)
            ThrowEndOfStream();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int EnsureArrayAvailable(long position, int count, int destinationLength, int elementSize)
    {
        long byteCount = (long)count * elementSize;
        EnsureAvailable(position, byteCount);
        if (count > destinationLength)
            ThrowDestinationTooSmall();
        if (byteCount > int.MaxValue)
            ThrowArrayTooLarge();
        return (int)byteCount;
    }

    [DoesNotReturn]
    private static void ThrowInvalidSeekPosition()
        => throw new ArgumentOutOfRangeException("position", "Position must be within the mapped input.");

    [DoesNotReturn]
    private static void ThrowNegativePosition()
        => throw new ArgumentOutOfRangeException("position", "Position must be non-negative.");

    [DoesNotReturn]
    private static void ThrowNegativeCount()
        => throw new ArgumentOutOfRangeException("count", "Count must be non-negative.");

    [DoesNotReturn]
    private static void ThrowDestinationTooSmall()
        => throw new ArgumentOutOfRangeException("count", "Count exceeds the destination span length.");

    [DoesNotReturn]
    private static void ThrowArrayTooLarge()
        => throw new ArgumentOutOfRangeException("count", "The requested array is too large for a byte span.");
}
