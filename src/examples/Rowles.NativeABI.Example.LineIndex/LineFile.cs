using System.Text;
using Microsoft.Win32.SafeHandles;
using Rowles.NativeABI.Attributes;
using Rowles.NativeABI.Example.LineIndex;

[assembly: NativeLibrary("lines")]
[assembly: NativeProject(typeof(LineFile), "lines_file")]
[assembly: NativeContract("lines_file_open", Owns = true)]

namespace Rowles.NativeABI.Example.LineIndex;

/// <summary>Finds any line of a large text file without reading the lines before it. Lines are numbered from 1. It can be used from several threads.</summary>
public sealed class LineFile : IDisposable
{
    private const int BlockSize = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);
    private readonly SafeFileHandle _file;
    private readonly List<long> _starts = [];
    private readonly long _length;

    private LineFile(SafeFileHandle file, CancellationToken cancel)
    {
        _file = file;
        bool unix = false, windows = false;
        var block = new byte[BlockSize];
        byte previous = 0;
        long start = 0;
        for (int read; (read = RandomAccess.Read(file, block, _length)) > 0; _length += read)
        {
            cancel.ThrowIfCancellationRequested();
            for (int i = 0; i < read; i++)
            {
                if (block[i] == '\n')
                {
                    _starts.Add(start);
                    start = _length + i + 1;
                    if (previous == '\r') windows = true;
                    else unix = true;
                }
                previous = block[i];
            }
        }
        if (start < _length) _starts.Add(start);
        Ending = (unix, windows) switch
        {
            (true, true) => LineEnding.Mixed,
            (true, false) => LineEnding.Unix,
            (false, true) => LineEnding.Windows,
            _ => LineEnding.None
        };
    }

    /// <summary>Gets the number of lines.</summary>
    public int Count => _starts.Count;

    /// <summary>Gets how the lines end.</summary>
    public LineEnding Ending { get; }

    /// <summary>Opens a file and finds where its lines start. The file must not change while it is open.</summary>
    public static LineFile Open(string path, CancellationToken cancel = default)
    {
        var file = File.OpenHandle(path, options: FileOptions.SequentialScan);
        try { return new LineFile(file, cancel); }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Gets a line without its ending.</summary>
    public string GetLine(int line)
    {
        try { return Utf8.GetString(Read(line)); }
        catch (DecoderFallbackException failure) { throw new InvalidTextException(line, failure); }
    }

    /// <summary>Finds the first line, from a given one on, that contains the text. Returns 0 when there is none.</summary>
    public int Find(int from, string text, CancellationToken cancel = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(from, 1);
        ArgumentException.ThrowIfNullOrEmpty(text);
        var wanted = Utf8.GetBytes(text);
        for (int line = from; line <= Count; line++)
        {
            cancel.ThrowIfCancellationRequested();
            if (Read(line).AsSpan().IndexOf(wanted) >= 0) return line;
        }
        return 0;
    }

    /// <summary>Measures the file and its lines.</summary>
    public LineSummary Summarise()
    {
        var summary = new LineSummary { Lines = Count, Bytes = _length };
        for (int line = 1; line <= Count; line++)
        {
            int bytes = Read(line).Length;
            if (bytes <= summary.LongestLineBytes) continue;
            summary.LongestLine = line;
            summary.LongestLineBytes = bytes;
        }
        return summary;
    }

    /// <summary>Gives the function each line's number, position and size in bytes, until it returns false. Returns how many it was given.</summary>
    /// <remarks>C callbacks need an attribute on the parameter, so this is exported by itself. It is internal because .NET callers can use a loop.</remarks>
    [NativeExport("lines_file_visit")]
    internal static int Visit(LineFile file, int from, [NativeSynchronous] Func<int, long, int, bool> visit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(from, 1);
        int given = 0;
        for (int line = from; line <= file.Count; line++)
        {
            given++;
            if (!visit(line, file._starts[line - 1], file.Read(line).Length)) break;
        }
        return given;
    }

    /// <summary>Closes the file.</summary>
    public void Dispose() => _file.Dispose();

    private byte[] Read(int line)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(line, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(line, Count);
        long start = _starts[line - 1];
        var data = new byte[checked((int)((line < Count ? _starts[line] : _length) - start))];
        for (int read = 0, more; read < data.Length; read += more)
        {
            more = RandomAccess.Read(_file, data.AsSpan(read), start + read);
            if (more == 0) throw new InvalidDataException("The file became shorter after it was opened.");
        }
        int length = data.Length;
        if (length > 0 && data[length - 1] == '\n') length--;
        if (length < data.Length && length > 0 && data[length - 1] == '\r') length--;
        return data[..length];
    }
}
