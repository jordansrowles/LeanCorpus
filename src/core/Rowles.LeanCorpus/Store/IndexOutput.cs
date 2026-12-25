using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;

namespace Rowles.LeanCorpus.Store;

/// <summary>
/// Buffered sequential writer backed by <see cref="FileStream"/> and
/// <see cref="ArrayPool{T}"/>. Used at index-build time only.
/// </summary>
public sealed class IndexOutput : IDisposable, ISequentialIndexOutput
{
    private const int BufferSize = 65536;

    private readonly Stream _stream;
    private byte[]? _buffer;
    private readonly bool _durable;
    private readonly bool _dropPageCache;
    private int _bufferPosition;
    private int _disposed;
    private readonly long _preallocationSize;
    private int _bufferFlushes;
    private long _bufferFlushTicks;

    /// <summary>Current logical write position (buffered + flushed).</summary>
    public long Position
    {
        get
        {
            ThrowIfDisposed();
            return _stream.Position + _bufferPosition;
        }
    }

    /// <summary>
    /// Creates a new file at <paramref name="filePath"/> and opens it for buffered sequential writing.
    /// </summary>
    /// <param name="filePath">The full path of the file to create.</param>
    /// <param name="durable">
    /// When <c>true</c>, <see cref="Dispose"/> calls <c>FileStream.Flush(flushToDisk: true)</c> so the
    /// file bytes are persisted to the storage device before the handle is released. Defaults to
    /// <c>false</c> to preserve historic non-durable behaviour for callers that don't need it.
    /// </param>
    /// <param name="dropPageCache">
    /// When <c>true</c> and running on Linux, <see cref="Dispose"/> calls <c>posix_fadvise(FADV_DONTNEED)</c>
    /// to release written pages from the page cache after closing. Do not use it for index files: searches read them
    /// next, and would wait for the disk. No effect on Windows or macOS. Defaults to <c>false</c>.
    /// </param>
    /// <param name="preallocationSize">
    /// Expected final file size used to reserve storage before large sequential writes. The logical
    /// file length still reflects bytes actually written. Defaults to zero when the size is unknown.
    /// </param>
    public IndexOutput(
        string filePath,
        bool durable = false,
        bool dropPageCache = false,
        long preallocationSize = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(preallocationSize);
        _stream = FileOpenRetry.CreateTrackedIndexFile(
            filePath,
            bufferSize: 1,
            options: FileOptions.SequentialScan,
            preallocationSize: preallocationSize);
        _buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        _bufferPosition = 0;
        _durable = durable;
        _dropPageCache = dropPageCache && OperatingSystem.IsLinux();
        _preallocationSize = preallocationSize;
        Diagnostics.StoreTelemetry.RecordOutputOpened();
    }

    /// <summary>
    /// Seeks to an absolute position. Flushes the buffer first to ensure consistency.
    /// Use sparingly — this forces a buffer flush.
    /// </summary>
    public void Seek(long position)
    {
        ThrowIfDisposed();
        FlushBuffer();
        _stream.Seek(position, SeekOrigin.Begin);
    }

    /// <summary>Writes the bytes from the given span to the output, flushing the internal buffer as needed.</summary>
    /// <param name="data">The bytes to write.</param>
    public void WriteBytes(ReadOnlySpan<byte> data)
    {
        ThrowIfDisposed();
        var buffer = _buffer!;
        int offset = 0;
        while (offset < data.Length)
        {
            int remaining = BufferSize - _bufferPosition;
            int toCopy = Math.Min(remaining, data.Length - offset);
            data.Slice(offset, toCopy).CopyTo(buffer.AsSpan(_bufferPosition, toCopy));
            _bufferPosition += toCopy;
            offset += toCopy;

            if (_bufferPosition == BufferSize)
                FlushBuffer();
        }
    }

    /// <summary>Writes all bytes from the given array to the output.</summary>
    /// <param name="data">The byte array to write.</param>
    public void WriteBytes(byte[] data)
    {
        ThrowIfDisposed();
        WriteBytes(data.AsSpan());
    }

    /// <summary>Writes a 32-bit signed integer in little-endian byte order.</summary>
    /// <param name="value">The integer to write.</param>
    public void WriteInt32(int value)
    {
        ThrowIfDisposed();
        Span<byte> tmp = stackalloc byte[sizeof(int)];
        Unsafe.WriteUnaligned(ref tmp[0], value);
        WriteBytes(tmp);
    }

    /// <summary>Writes a 64-bit signed integer in little-endian byte order.</summary>
    /// <param name="value">The long integer to write.</param>
    public void WriteInt64(long value)
    {
        ThrowIfDisposed();
        Span<byte> tmp = stackalloc byte[sizeof(long)];
        Unsafe.WriteUnaligned(ref tmp[0], value);
        WriteBytes(tmp);
    }

    /// <summary>Writes a 32-bit single-precision floating-point value.</summary>
    /// <param name="value">The float to write.</param>
    public void WriteSingle(float value)
    {
        ThrowIfDisposed();
        Span<byte> tmp = stackalloc byte[sizeof(float)];
        Unsafe.WriteUnaligned(ref tmp[0], value);
        WriteBytes(tmp);
    }

    /// <summary>Writes a boolean as a single byte (0 or 1).</summary>
    /// <param name="value">The boolean value to write.</param>
    public void WriteBoolean(bool value)
    {
        ThrowIfDisposed();
        WriteByte(value ? (byte)1 : (byte)0);
    }

    /// <summary>Writes a single byte to the output, flushing the buffer if it is full.</summary>
    /// <param name="value">The byte to write.</param>
    public void WriteByte(byte value)
    {
        ThrowIfDisposed();
        if (_bufferPosition == BufferSize)
            FlushBuffer();

        _buffer![_bufferPosition++] = value;
    }

    /// <summary>
    /// Writes a non-negative integer using 7-bit encoding,
    /// compatible with <see cref="System.IO.BinaryWriter.Write7BitEncodedInt"/>.
    /// Small values (0–127) consume a single byte.
    /// </summary>
    public void Write7BitEncodedInt(int value)
    {
        ThrowIfDisposed();
        uint v = (uint)value;
        Span<byte> buf = stackalloc byte[5];
        int pos = 0;
        while (v >= 0x80)
        {
            buf[pos++] = (byte)(v | 0x80);
            v >>= 7;
        }
        buf[pos++] = (byte)v;
        WriteBytes(buf[..pos]);
    }

    /// <summary>
    /// Writes a length-prefixed UTF-8 string, compatible with
    /// <see cref="System.IO.BinaryWriter.Write(string)"/>.
    /// </summary>
    public void WriteString(string value)
    {
        ThrowIfDisposed();
        int byteCount = Encoding.UTF8.GetByteCount(value);
        Write7BitEncodedInt(byteCount);
        if (byteCount <= 256)
        {
            Span<byte> buf = stackalloc byte[256];
            Encoding.UTF8.GetBytes(value, buf);
            WriteBytes(buf[..byteCount]);
        }
        else
        {
            WriteBytes(Encoding.UTF8.GetBytes(value));
        }
    }

    /// <summary>
    /// Writes a char span as raw UTF-8 bytes (no length prefix).
    /// Compatible with <see cref="System.IO.BinaryWriter.Write(char[])"/>.
    /// </summary>
    public void WriteChars(ReadOnlySpan<char> chars)
    {
        ThrowIfDisposed();
        int byteCount = Encoding.UTF8.GetByteCount(chars);
        if (byteCount <= 256)
        {
            Span<byte> buf = stackalloc byte[256];
            Encoding.UTF8.GetBytes(chars, buf);
            WriteBytes(buf[..byteCount]);
        }
        else
        {
            WriteBytes(Encoding.UTF8.GetBytes(chars.ToArray(), 0, chars.Length));
        }
    }

    /// <summary>
    /// Writes a non-negative integer using variable-length encoding (LEB128).
    /// Small values (0–127) consume a single byte. Encodes into a local buffer
    /// then writes all bytes in one call to reduce per-byte overhead.
    /// </summary>
    public void WriteVarInt(int value)
    {
        ThrowIfDisposed();
        uint v = (uint)value;
        // Max 5 bytes for a 32-bit varint
        Span<byte> buf = stackalloc byte[5];
        int pos = 0;
        while (v >= 0x80)
        {
            buf[pos++] = (byte)(v | 0x80);
            v >>= 7;
        }
        buf[pos++] = (byte)v;
        WriteBytes(buf[..pos]);
    }

    /// <summary>Writes a non-negative 64-bit integer as unsigned LEB128 (at most 10 bytes).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is negative.</exception>
    public void WriteVarInt64(long value)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ulong v = (ulong)value;
        Span<byte> buf = stackalloc byte[10];
        int pos = 0;
        while (v >= 0x80)
        {
            buf[pos++] = (byte)(v | 0x80);
            v >>= 7;
        }
        buf[pos++] = (byte)v;
        WriteBytes(buf[..pos]);
    }

    /// <summary>Flushes the internal write buffer to the underlying file stream.</summary>
    public void Flush()
    {
        ThrowIfDisposed();
        FlushBuffer();
    }

    private void FlushBuffer()
    {
        if (_bufferPosition > 0)
        {
            // One timestamp pair per 64 KiB buffer; recorded once on close (ADR055).
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _stream.Write(_buffer!, 0, _bufferPosition);
            _bufferFlushTicks += System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;
            _bufferFlushes++;
            _bufferPosition = 0;
        }
    }

    /// <summary>Flushes remaining buffered data and releases all resources.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            FlushBuffer();
            if (_durable)
                FileOpenRetry.FlushToDisk(_stream);
        }
        finally
        {
            if (_dropPageCache)
            {
                try
                {
                    NativeMethods.posix_fadvise(FileOperationInterception.Underlying(_stream).SafeFileHandle, 0, _stream.Length, NativeMethods.POSIX_FADV_DONTNEED);
                }
                catch (Exception ex) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "posix_fadvise during dispose"); }
            }
            var buffer = Interlocked.Exchange(ref _buffer, null);
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
            long bytesWritten = Diagnostics.StoreTelemetry.IsOutputSizeMeasured ? SafeLength(_stream) : 0;
            _stream.Dispose();
            Diagnostics.StoreTelemetry.RecordOutputClosed(bytesWritten, _bufferFlushes, _bufferFlushTicks, _preallocationSize);
        }
    }

    private static long SafeLength(Stream stream)
    {
        try { return stream.Length; }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { return 0; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
