using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Rowles.NativeABI.Runtime;

namespace Rowles.NativeABI.Tests.Benchmarks;

[InProcess]
[SuppressMessage("Security", "S6640:Unsafe code blocks should not be used",
    Justification = "Measures calls through the exported C functions, which take pointers.")]
public unsafe class NativeCalls
{
    private delegate* unmanaged[Cdecl]<nint, int*, nint, int> _count;
    private delegate* unmanaged[Cdecl]<nint, int, NativeBuffer*, nint, int> _line;
    private delegate* unmanaged[Cdecl]<nint, int, int*, nint, int> _item;
    private delegate* unmanaged[Cdecl]<nint, int*, nuint, nuint*, nint, int> _copy;
    private delegate* unmanaged[Cdecl]<NativeBuffer*, nint, int> _release;
    private delegate* unmanaged[Cdecl]<nint, nint, int> _free;
    private nint _file;
    private nint _list;
    private string _path = "";
    private readonly int[] _values = new int[1024];

    public static void Main() => BenchmarkRunner.Run<NativeCalls>();

    [GlobalSetup]
    public void Setup()
    {
        var library = NativeLibrary.Load(Environment.GetEnvironmentVariable("ABI_LINES_LIBRARY")
            ?? throw new InvalidOperationException("Set ABI_LINES_LIBRARY to the path of the line index library."));
        void* Symbol(string name) => (void*)NativeLibrary.GetExport(library, "lines_" + name);
        _count = (delegate* unmanaged[Cdecl]<nint, int*, nint, int>)Symbol("file_get_count");
        _line = (delegate* unmanaged[Cdecl]<nint, int, NativeBuffer*, nint, int>)Symbol("file_get_line");
        _item = (delegate* unmanaged[Cdecl]<nint, int, int*, nint, int>)Symbol("list_get_int");
        _copy = (delegate* unmanaged[Cdecl]<nint, int*, nuint, nuint*, nint, int>)Symbol("list_copy_int");
        _release = (delegate* unmanaged[Cdecl]<NativeBuffer*, nint, int>)Symbol("buffer_free");
        _free = (delegate* unmanaged[Cdecl]<nint, nint, int>)Symbol("free");
        var open = (delegate* unmanaged[Cdecl]<byte*, nuint, nint, nint*, nint, int>)Symbol("file_open");
        var find = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, nint, nint*, nint, int>)Symbol("file_find");
        _path = Path.Combine(AppContext.BaseDirectory, "lines.txt");
        File.WriteAllLines(_path, Enumerable.Repeat("line", _values.Length));
        nint file, list;
        fixed (byte* path = System.Text.Encoding.UTF8.GetBytes(_path)) Check(open(path, (nuint)System.Text.Encoding.UTF8.GetByteCount(_path), 0, &file, 0));
        fixed (byte* text = "line"u8) Check(find(file, text, 4, 0, &list, 0));
        _file = file;
        _list = list;
        if (Call() != _values.Length || Bulk() != Individual() || Text() != 4)
            throw new InvalidOperationException("Unexpected results.");
    }

    [GlobalCleanup]
    public void Close()
    {
        Check(_free(_list, 0));
        Check(_free(_file, 0));
        File.Delete(_path);
    }

    private static void Check(int status)
    {
        if (status != 0) throw new InvalidOperationException($"Native status {status}");
    }

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public int Call()
    {
        int result;
        Check(_count(_file, &result, 0));
        return result;
    }

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public nuint Text()
    {
        NativeBuffer result;
        Check(_line(_file, 1, &result, 0));
        Check(_release(&result, 0));
        return result.Len;
    }

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public int Individual()
    {
        fixed (int* data = _values)
            for (int i = 0; i < _values.Length; i++) Check(_item(_list, i, &data[i], 0));
        return _values[^1];
    }

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public int Bulk()
    {
        nuint written;
        fixed (int* data = _values) Check(_copy(_list, data, (nuint)_values.Length, &written, 0));
        if (written != (nuint)_values.Length) throw new InvalidOperationException("Short copy.");
        return _values[^1];
    }
}
