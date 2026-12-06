namespace Rowles.LeanCorpus.AdminUI;

/// <summary>Formatting helpers for the views.</summary>
public static class AdminFormat
{
    /// <summary>Formats a byte count with binary units.</summary>
    public static string Bytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KiB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.0} MiB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.00} GiB",
    };
}
