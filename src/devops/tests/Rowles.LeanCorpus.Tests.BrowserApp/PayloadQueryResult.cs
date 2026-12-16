namespace Rowles.LeanCorpus.Tests.BrowserApp;

/// <summary>One query outcome compared between the desktop builder and the browser reader.</summary>
public sealed record PayloadQueryResult(string Key, int TotalHits, string[] Ids, float[] Scores);
