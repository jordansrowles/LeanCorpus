namespace Rowles.LeanCorpus.Tests.BrowserApp;

/// <summary>One file of a prebuilt index payload.</summary>
public sealed record PayloadFile(string Name, long Length, string Sha256);
