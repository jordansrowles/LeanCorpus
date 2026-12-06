namespace Rowles.LeanCorpus.AdminUI.Models;

/// <summary>Result of an action, shown as a status message.</summary>
public sealed record OperationOutcome(bool Succeeded, string Message);
