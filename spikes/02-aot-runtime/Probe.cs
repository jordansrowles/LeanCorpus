using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static unsafe class Probe
{
    // First call into the library with a stack buffer in the exported frame: dotnet/runtime #136201.
    [UnmanagedCallersOnly(EntryPoint = "probe_stackalloc", CallConvs = [typeof(CallConvCdecl)])]
    public static int StackAlloc(int n)
    {
        byte* buffer = stackalloc byte[256];
        for (int i = 0; i < 256; i++) buffer[i] = (byte)(i + n);
        return buffer[n & 255];
    }

    [UnmanagedCallersOnly(EntryPoint = "probe_noop", CallConvs = [typeof(CallConvCdecl)])]
    public static int Noop(int n) => n + 1;

    [UnmanagedCallersOnly(EntryPoint = "probe_alloc", CallConvs = [typeof(CallConvCdecl)])]
    public static nint Alloc() => GCHandle.ToIntPtr(GCHandle.Alloc(new object()));

    [UnmanagedCallersOnly(EntryPoint = "probe_free", CallConvs = [typeof(CallConvCdecl)])]
    public static void Free(nint h) => GCHandle.FromIntPtr(h).Free();

    // Touches a handle after a free, to see what raw GCHandle pointers do when misused.
    [UnmanagedCallersOnly(EntryPoint = "probe_use", CallConvs = [typeof(CallConvCdecl)])]
    public static int Use(nint h)
    {
        try { return GCHandle.FromIntPtr(h).Target is null ? -1 : 1; }
        catch (Exception) { return -2; }
    }

    [UnmanagedCallersOnly(EntryPoint = "probe_throw", CallConvs = [typeof(CallConvCdecl)])]
    public static int Throw() => throw new InvalidOperationException("escaped");

    [UnmanagedCallersOnly(EntryPoint = "probe_gc", CallConvs = [typeof(CallConvCdecl)])]
    public static long Gc(int mb)
    {
        for (int i = 0; i < mb; i++) GC.KeepAlive(new byte[1 << 20]);
        GC.Collect();
        return GC.CollectionCount(2);
    }

    [UnmanagedCallersOnly(EntryPoint = "probe_info", CallConvs = [typeof(CallConvCdecl)])]
    public static int Info(byte* destination, int capacity)
    {
        var text = $"{RuntimeInformation.FrameworkDescription}; server GC {System.Runtime.GCSettings.IsServerGC}; processors {Environment.ProcessorCount}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= capacity) bytes.CopyTo(new Span<byte>(destination, capacity));
        return bytes.Length;
    }
}
