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
    private delegate* unmanaged[Cdecl]<int, int*, nint, int> _duration;
    private delegate* unmanaged[Cdecl]<nint, int*, nint, int> _count;
    private delegate* unmanaged[Cdecl]<nint, int, int*, nint, int> _item;
    private delegate* unmanaged[Cdecl]<nint, int*, nuint, nuint*, nint, int> _copy;
    private delegate* unmanaged[Cdecl]<NativeBuffer*, nint, int> _bytes;
    private delegate* unmanaged[Cdecl]<NativeBuffer*, nint, int> _release;
    private delegate* unmanaged[Cdecl]<nint, nint, int> _free;
    private nint _list;
    private readonly int[] _values = new int[1024];

    public static void Main() => BenchmarkRunner.Run<NativeCalls>();

    [GlobalSetup]
    public void Setup()
    {
        var library = NativeLibrary.Load(Environment.GetEnvironmentVariable("ABI_ZOO_LIBRARY")
            ?? throw new InvalidOperationException("Set ABI_ZOO_LIBRARY to the qualified library path."));
        void* Symbol(string name) => (void*)NativeLibrary.GetExport(library, "zoo_" + name);
        _duration = (delegate* unmanaged[Cdecl]<int, int*, nint, int>)Symbol("feed_duration");
        _count = (delegate* unmanaged[Cdecl]<nint, int*, nint, int>)Symbol("list_count");
        _item = (delegate* unmanaged[Cdecl]<nint, int, int*, nint, int>)Symbol("list_get_int");
        _copy = (delegate* unmanaged[Cdecl]<nint, int*, nuint, nuint*, nint, int>)Symbol("list_copy_int");
        _bytes = (delegate* unmanaged[Cdecl]<NativeBuffer*, nint, int>)Symbol("bytes");
        _release = (delegate* unmanaged[Cdecl]<NativeBuffer*, nint, int>)Symbol("buffer_free");
        _free = (delegate* unmanaged[Cdecl]<nint, nint, int>)Symbol("free");
        var diets = (delegate* unmanaged[Cdecl]<int*, nuint, int*, int*, nint*, nint, int>)Symbol("diets");
        Array.Fill(_values, 1);
        int first = 0, last;
        nint list;
        fixed (int* data = _values)
            Check(diets(data, (nuint)_values.Length, &first, &last, &list, 0));
        _list = list;
        if (Lookup() != _values.Length || Bulk() != Individual() || Call() != 180 || MarshalBytes() != 4)
            throw new InvalidOperationException("Unexpected Zoo results.");
    }

    [GlobalCleanup]
    public void Close() => Check(_free(_list, 0));

    private static void Check(int status)
    {
        if (status != 0) throw new InvalidOperationException($"Native status {status}");
    }

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public int Call()
    {
        int result;
        Check(_duration(3, &result, 0));
        return result;
    }

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public int Lookup()
    {
        int result;
        Check(_count(_list, &result, 0));
        return result;
    }

    [Benchmark, MethodImpl(MethodImplOptions.NoInlining)]
    public nuint MarshalBytes()
    {
        NativeBuffer result;
        Check(_bytes(&result, 0));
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
