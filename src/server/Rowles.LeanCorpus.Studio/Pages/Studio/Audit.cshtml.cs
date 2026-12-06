using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.Server.Security.Audit;

namespace Rowles.LeanCorpus.Studio.Pages.Studio;

/// <summary>Audit log viewer.</summary>
public sealed class AuditModel(AuditLogReader reader, JsonlAuditPublisher publisher) : StudioPageModel
{
    /// <summary>Whether records are reaching the log.</summary>
    public AuditWriterStatus WriterStatus => publisher.Status;

    /// <summary>Records, newest first.</summary>
    public IReadOnlyList<AuditRecord> Records { get; private set; } = [];

    /// <summary>Subject filter.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Subject { get; set; }

    /// <summary>Operation filter.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Operation { get; set; }

    /// <summary>Index filter.</summary>
    [BindProperty(SupportsGet = true)]
    public string? IndexName { get; set; }

    /// <summary>Show only failures.</summary>
    [BindProperty(SupportsGet = true)]
    public bool FailuresOnly { get; set; }

    /// <summary>Loads the records.</summary>
    public void OnGet() => Records = reader.ReadRecent(500, new AuditQuery(
        string.IsNullOrWhiteSpace(Subject) ? null : Subject.Trim(),
        string.IsNullOrWhiteSpace(Operation) ? null : Operation.Trim(),
        string.IsNullOrWhiteSpace(IndexName) ? null : IndexName.Trim(),
        FailuresOnly));
}
