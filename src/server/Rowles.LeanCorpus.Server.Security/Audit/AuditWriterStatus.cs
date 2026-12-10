namespace Rowles.LeanCorpus.Server.Security.Audit;

/// <summary>Whether audit records are reaching the log.</summary>
/// <param name="PendingRecords">Records waiting to be written after a write failed; zero while the log is writable.</param>
/// <param name="LostRecords">Records dropped since start because the spool was full or the server stopped.</param>
/// <param name="LastFailureUtc">When writing last failed.</param>
/// <param name="LastFailure">Why writing last failed.</param>
public sealed record AuditWriterStatus(long PendingRecords, long LostRecords, DateTimeOffset? LastFailureUtc, string? LastFailure)
{
    /// <summary>Gets whether every record so far has been written or is still being written.</summary>
    public bool IsComplete => PendingRecords == 0 && LostRecords == 0;
}
