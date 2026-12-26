#nullable enable
using System;
using System.Runtime.InteropServices;

namespace Rowles.NativeABI.Runtime;

internal static class NativeProcess
{
    // Environment.ProcessId is cached across fork. Read the kernel PID on each Linux call.
    private static readonly int Parent = Current();
    static NativeProcess() { }
    public static bool Forked => HasForked(Parent);
    internal static bool HasForked(int parent) => Current() != parent;
    private static int Current() => OperatingSystem.IsLinux() ? getpid() : Environment.ProcessId;

    [DllImport("libc")] private static extern int getpid();
}
