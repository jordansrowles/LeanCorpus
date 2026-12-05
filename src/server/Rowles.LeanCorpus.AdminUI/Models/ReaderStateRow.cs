namespace Rowles.LeanCorpus.AdminUI.Models;

/// <summary>Reader manager state.</summary>
public sealed record ReaderStateRow(int ActiveReaders, int ActiveLeases, long Refreshes, long RefreshFailures, long DisposedReaders, string? LastRefreshError);
