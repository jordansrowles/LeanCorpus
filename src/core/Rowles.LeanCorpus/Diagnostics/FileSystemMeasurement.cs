using System.Diagnostics;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// Opt-in, trace-correlated filesystem timings on the investigation-only
/// <c>Rowles.LeanCorpus.FileSystem</c> source (ADR055). One span per physical operation, so it is kept
/// apart from the operational <c>Rowles.LeanCorpus</c> source and its names are listed in the
/// observability activity inventory.
/// </summary>
internal static class FileSystemMeasurement
{
    internal const string SourceName = LeanCorpusTelemetry.InvestigationActivitySourceName;
    internal static readonly ActivitySource Source = new(SourceName, LeanCorpusTelemetry.Version);

    /// <summary>Prefix shared by every span on this source.</summary>
    internal const string Prefix = "leancorpus.store.";

    internal const string FileReadOpen = Prefix + "file.read_open";
    internal const string FileFlush = Prefix + "file.flush";
    internal const string FileSync = Prefix + "file.sync";
    internal const string FileDelete = Prefix + "file.delete";
    internal const string FileMove = Prefix + "file.move";
    internal const string FileCopy = Prefix + "file.copy";
    internal const string FileAtomicWrite = Prefix + "file.atomic_write";
    internal const string FileWritten = Prefix + "file.written";
    internal const string FileCreated = Prefix + "file.created";
    internal const string DirectorySync = Prefix + "directory.sync";
    internal const string DirectoryMove = Prefix + "directory.move";
    internal const string DirectoryDelete = Prefix + "directory.delete";
    internal const string Retry = Prefix + "retry";
    internal const string BackupFileCopy = Prefix + "backup.file_copy";
    internal const string DeleteDeferred = Prefix + "delete.deferred";
    internal const string DeleteFinaliser = Prefix + "delete.finaliser";
    internal const string InputOpen = Prefix + "input.open";
    internal const string InputDrain = Prefix + "input.drain";
    internal const string InputFinaliserRelease = Prefix + "input.finaliser_release";
    internal const string MmapOpen = Prefix + "mmap.open";
    internal const string MmapClose = Prefix + "mmap.close";
    internal const string MmapFinaliserClose = Prefix + "mmap.finaliser_close";
    internal const string MmapFile = Prefix + "mmap.file";
    internal const string MmapView = Prefix + "mmap.view";

    /// <summary>Bytes transferred or written by the operation.</summary>
    internal const string BytesTag = "store.bytes";

    /// <summary>Delay before the retry, in milliseconds.</summary>
    internal const string RetryDelayTag = "store.retry_delay_ms";

    /// <summary>Directory persistence result, using the persistence metric's <c>result</c> values.</summary>
    internal const string ResultTag = "store.result";

    /// <summary>Whether an atomic write was durable.</summary>
    internal const string DurableTag = "store.durable";

    internal static Activity? Start(string operation) => Source.StartActivity(operation);

    internal static Activity? Start(string operation, ActivityContext parentContext) =>
        Source.StartActivity(operation, ActivityKind.Internal, parentContext);

    internal static ActivityContext CaptureContext() => Source.HasListeners()
        ? Activity.Current?.Context ?? default : default;

    internal static void Record(string operation, long bytes = 0)
    {
        using var activity = Start(operation);
        activity?.SetTag(BytesTag, bytes);
    }
}
