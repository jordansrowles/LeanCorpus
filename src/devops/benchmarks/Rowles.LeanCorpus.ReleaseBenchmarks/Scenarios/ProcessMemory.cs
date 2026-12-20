using System.Globalization;
using System.Runtime.InteropServices;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Scenarios;

/// <summary>Linux process memory and page-cache controls. Other systems report what the runtime offers.</summary>
internal static partial class ProcessMemory
{
    private const int AdviseDontNeed = 4;

    public static double ResidentBytes() => ReadStatus("VmRSS:") ?? Environment.WorkingSet;

    public static double PeakResidentBytes()
    {
        if (ReadStatus("VmHWM:") is { } peak)
            return peak;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.PeakWorkingSet64;
    }

    /// <summary>Restarts the kernel's peak counter so corpus loading does not count as ingest memory.</summary>
    public static void ResetPeak()
    {
        if (OperatingSystem.IsLinux())
            File.WriteAllText("/proc/self/clear_refs", "5");
    }

    /// <summary>
    /// Asks the kernel to drop the cached pages of a closed index. It needs no root access and leaves the
    /// rest of the page cache alone. Returns false where the request is not available.
    /// </summary>
    public static bool EvictFromPageCache(string directory)
    {
        if (!OperatingSystem.IsLinux())
            return false;
        var evicted = true;
        foreach (var path in Directory.GetFiles(directory))
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            RandomAccess.FlushToDisk(handle);
            evicted &= PosixFadvise((int)handle.DangerousGetHandle(), 0, 0, AdviseDontNeed) == 0;
        }
        return evicted;
    }

    private static double? ReadStatus(string field)
    {
        if (!OperatingSystem.IsLinux())
            return null;
        foreach (var line in File.ReadLines("/proc/self/status"))
            if (line.StartsWith(field, StringComparison.Ordinal))
                return 1024.0 * long.Parse(line.AsSpan(field.Length).Trim().ToString().Split(' ')[0], CultureInfo.InvariantCulture);
        return null;
    }

    [LibraryImport("libc", EntryPoint = "posix_fadvise")]
    private static partial int PosixFadvise(int descriptor, long offset, long length, int advice);
}
