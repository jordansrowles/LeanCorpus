using System.Diagnostics.CodeAnalysis;
using System.Text;

#if ROWLES_TEXT
using System.IO.MemoryMappedFiles;
#else
using Rowles.LeanCorpus.Store;
#endif

namespace Rowles.LeanCorpus.Analysis.Tokenisers;

/// <summary>
/// Read-only bytes of a binary lexicon, read in place where the source allows it.
/// </summary>
/// <remarks>
/// An embedded resource is an <see cref="UnmanagedMemoryStream"/> over the loaded assembly image,
/// so it is read without a copy, which matters most in the browser. Files are memory mapped
/// (LeanCorpus uses its Store input for this). Streams without an unmanaged address are copied once into an array.
/// </remarks>
internal abstract class LexiconStorage : IDisposable
{
    internal abstract long Length { get; }

    /// <summary>Returns <paramref name="count"/> bytes starting at <paramref name="offset"/>.</summary>
    internal abstract ReadOnlySpan<byte> Read(long offset, int count);

    public abstract void Dispose();

    /// <summary>Opens a lexicon file.</summary>
    internal static LexiconStorage OpenFile(string path)
    {
#if ROWLES_TEXT
        try
        {
            return MappedFileStorage.Open(path);
        }
        catch (PlatformNotSupportedException)
        {
            // Browsers have no memory-mapped files.
            return new ArrayStorage(File.ReadAllBytes(path));
        }
#else
        return new IndexInputStorage(new IndexInput(path));
#endif
    }

    /// <summary>Takes ownership of <paramref name="stream"/> and reads it in place when possible.</summary>
    internal static LexiconStorage FromStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream is UnmanagedMemoryStream unmanaged && unmanaged.CanRead)
        {
            try
            {
                return new UnmanagedStreamStorage(unmanaged);
            }
            catch (NotSupportedException)
            {
                // SafeBuffer-backed streams, including mapped views, have no PositionPointer.
                // Keep ownership and use the ordinary stream-copy path below.
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        try
        {
            using var copy = new MemoryStream(stream.CanSeek ? checked((int)Math.Max(0, stream.Length - stream.Position)) : 0);
            stream.CopyTo(copy);
            return new ArrayStorage(copy.ToArray());
        }
        finally
        {
            stream.Dispose();
        }
    }

    internal sealed class ArrayStorage(byte[] data) : LexiconStorage
    {
        internal override long Length => data.LongLength;

        internal override ReadOnlySpan<byte> Read(long offset, int count)
        {
            if (offset < 0 || count < 0 || offset > data.LongLength - count)
                throw new EndOfStreamException();
            return data.AsSpan((int)offset, count);
        }

        public override void Dispose()
        {
        }
    }

    // ADR056 requires in-place resource reads. The stream owns the pointer and remains open
    // until the dictionary's write lock excludes all tokenisation leases. Every slice is
    // range checked before pointer arithmetic, and no writable pointer escapes this class.
    [SuppressMessage("Security", "S6640:Unsafe code blocks should not be used",
        Justification = "ADR056 zero-copy resource access: owned stream, checked slices and dictionary lifetime leases protect the read-only pointer.")]
    private sealed unsafe class UnmanagedStreamStorage : LexiconStorage
    {
        private readonly UnmanagedMemoryStream _stream;
        private readonly byte* _start;
        private readonly long _length;
        private bool _disposed;

        internal UnmanagedStreamStorage(UnmanagedMemoryStream stream)
        {
            _stream = stream;
            _length = stream.Length - stream.Position;
            if (_length < 0)
                throw new InvalidDataException("Lexicon stream position exceeds its length.");
            _start = stream.PositionPointer;
        }

        internal override long Length => _length;

        internal override ReadOnlySpan<byte> Read(long offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (offset < 0 || count < 0 || offset > _length - count)
                throw new EndOfStreamException();
            return new ReadOnlySpan<byte>(_start + offset, count);
        }

        public override void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _stream.Dispose();
        }
    }

#if ROWLES_TEXT
    [SuppressMessage("Security", "S6640:Unsafe code blocks should not be used",
        Justification = "ADR056 zero-copy file access: acquired view handle, checked slices and dictionary lifetime leases protect the read-only pointer.")]
    private sealed unsafe class MappedFileStorage : LexiconStorage
    {
        private readonly MemoryMappedFile _file;
        private readonly MemoryMappedViewAccessor _view;
        private readonly byte* _start;
        private readonly long _length;
        private bool _disposed;

        private MappedFileStorage(MemoryMappedFile file, MemoryMappedViewAccessor view, long length)
        {
            _file = file;
            _view = view;
            _length = length;
            byte* pointer = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            _start = pointer + view.PointerOffset;
        }

        internal static LexiconStorage Open(string path)
        {
            long length = new FileInfo(path).Length;
            if (length == 0)
                return new ArrayStorage([]);

            var file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, mapName: null, 0, MemoryMappedFileAccess.Read);
            try
            {
                var view = file.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
                try
                {
                    return new MappedFileStorage(file, view, length);
                }
                catch
                {
                    view.Dispose();
                    throw;
                }
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        internal override long Length => _length;

        internal override ReadOnlySpan<byte> Read(long offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (offset < 0 || count < 0 || offset > _length - count)
                throw new EndOfStreamException();
            return new ReadOnlySpan<byte>(_start + offset, count);
        }

        public override void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _file.Dispose();
        }
    }
#else
    private sealed class IndexInputStorage(IndexInput input) : LexiconStorage
    {
        internal override long Length => input.Length;

        // Borrowed, not copied: the owning dictionary keeps the input open and its lifetime lock
        // stops reads once it is disposed.
        internal override ReadOnlySpan<byte> Read(long offset, int count)
        {
            long position = offset;
            return input.BorrowSpan(count, ref position);
        }

        public override void Dispose() => input.Dispose();
    }
#endif
}

/// <summary>File access for lexicon loading and compilation in both builds of the analysis source.</summary>
/// <remarks>LeanCorpus routes file access through its Store; Rowles.Text uses the BCL directly.</remarks>
internal static class LexiconFiles
{
    internal static bool Exists(string path)
    {
#if ROWLES_TEXT
        return File.Exists(path);
#else
        return FileOpenRetry.FileExists(path);
#endif
    }

    internal static bool DirectoryExists(string path)
    {
#if ROWLES_TEXT
        return Directory.Exists(path);
#else
        return FileOpenRetry.DirectoryExists(path);
#endif
    }

    internal static Stream OpenRead(string path)
    {
#if ROWLES_TEXT
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
#else
        return FileOpenRetry.OpenRead(path);
#endif
    }

    internal static Stream Create(string path)
    {
#if ROWLES_TEXT
        return new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);
#else
        return FileOpenRetry.Open(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
#endif
    }

    internal static string[] GetFiles(string directory, string pattern)
    {
#if ROWLES_TEXT
        return Directory.GetFiles(directory, pattern);
#else
        return FileOpenRetry.GetFiles(directory, pattern);
#endif
    }

    internal static TextReader OpenText(Stream stream, Encoding encoding, bool leaveOpen = false)
    {
#if ROWLES_TEXT
        return new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 1 << 16, leaveOpen: leaveOpen);
#else
        return FileOpenRetry.OpenTextReader(stream, encoding, leaveOpen);
#endif
    }
}
