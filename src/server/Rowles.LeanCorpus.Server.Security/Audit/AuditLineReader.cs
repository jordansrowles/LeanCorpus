using System.Text.Json;
using Rowles.LeanCorpus.Server.Security.Serialisation;

namespace Rowles.LeanCorpus.Server.Security.Audit;

/// <summary>Reads the records of an audit file without holding the file in memory.</summary>
internal static class AuditLineReader
{
    private const int BlockSize = 64 * 1024;

    // A record is a few kilobytes at most. Anything longer is damage, and is skipped.
    private const int MaximumLineLength = 1024 * 1024;

    /// <summary>Opens an audit file while the server may still write to it, move it or delete it. Null when it is gone.</summary>
    internal static FileStream? TryOpen(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Returns the readable records from the end of the file to its start.</summary>
    internal static IEnumerable<AuditRecord> ReadBackwards(Stream stream)
    {
        long position = stream.Length;
        byte[] unfinished = [];
        while (position > 0)
        {
            int size = (int)Math.Min(BlockSize, position);
            position -= size;
            byte[] block = new byte[size + unfinished.Length];
            stream.Position = position;
            // The writer cuts off a part it could not finish, so the end can be gone by now.
            int read = stream.ReadAtLeast(block.AsSpan(0, size), size, throwOnEndOfStream: false);
            if (read == size)
                unfinished.CopyTo(block, size);
            int end = read == size ? block.Length : read;
            while (block.AsSpan(0, end).LastIndexOf((byte)'\n') is var newline and >= 0)
            {
                if (Parse(block.AsSpan(newline + 1, end - newline - 1)) is { } record)
                    yield return record;
                end = newline;
            }
            unfinished = end <= MaximumLineLength ? block[..end] : [];
        }
        if (Parse(unfinished) is { } first)
            yield return first;
    }

    /// <summary>
    /// Finds where the first record starts that is not older than <paramref name="oldest"/>, or the end of the file.
    /// Damaged lines before it go with the older records. Returns zero when no record is older.
    /// </summary>
    internal static long FindFirstKept(Stream stream, DateTimeOffset oldest)
    {
        byte[] buffer = new byte[BlockSize];
        int filled = 0;
        long position = 0;
        bool hasOlder = false;
        while (true)
        {
            int read = stream.Read(buffer, filled, buffer.Length - filled);
            filled += read;
            int start = 0;
            while (buffer.AsSpan(start, filled - start).IndexOf((byte)'\n') is var length and >= 0)
            {
                AuditRecord? record = Parse(buffer.AsSpan(start, length));
                if (record is not null && record.TimeUtc >= oldest)
                    return hasOlder ? position : 0;
                hasOlder |= record is not null;
                start += length + 1;
                position += length + 1;
            }
            if (read == 0)
                return hasOlder ? position : 0;
            buffer.AsSpan(start, filled - start).CopyTo(buffer);
            filled -= start;
            if (filled == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);
        }
    }

    /// <summary>Reads one line as a record. Null when it is empty or damaged.</summary>
    internal static AuditRecord? Parse(ReadOnlySpan<byte> line)
    {
        if (line.IsEmpty)
            return null;
        try
        {
            return JsonSerializer.Deserialize(line, AuditJsonContext.Default.AuditRecord);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
