namespace Rowles.LeanCorpus.Store;

/// <summary>
/// The system could not force a file or directory to disk. It may report that only once, and forget the data that it could
/// not write, so a later attempt that succeeds proves nothing. A file that could not be opened gives another exception, and
/// can be tried again.
/// </summary>
internal sealed class DiskSyncException(string message, int error) : IOException(message, error);
