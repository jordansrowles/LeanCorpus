namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>Raised when a scan outlives the server's maximum scan duration.</summary>
public sealed class ScanExpiredException(string message) : Exception(message);
