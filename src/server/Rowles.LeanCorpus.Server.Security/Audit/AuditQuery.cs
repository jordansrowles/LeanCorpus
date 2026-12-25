namespace Rowles.LeanCorpus.Server.Security.Audit;

/// <summary>Filters for reading the audit log.</summary>
/// <param name="Subject">Only records for this subject.</param>
/// <param name="Operation">Only records for this operation kind.</param>
/// <param name="IndexName">Only records for this index.</param>
/// <param name="FailuresOnly">Only failed operations.</param>
public sealed record AuditQuery(string? Subject = null, string? Operation = null, string? IndexName = null, bool FailuresOnly = false);
