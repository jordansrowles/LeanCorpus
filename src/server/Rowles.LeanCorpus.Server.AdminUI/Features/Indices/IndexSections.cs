namespace Rowles.LeanCorpus.Server.AdminUI.Features.Indices;

/// <summary>The sections of an index's workspace, as they appear in its URL.</summary>
public static class IndexSections
{
    /// <summary>Statistics, health, schema and segments.</summary>
    public const string Overview = "overview";

    /// <summary>Reading, writing and deleting documents.</summary>
    public const string Documents = "documents";

    /// <summary>The search workbench.</summary>
    public const string Search = "search";

    /// <summary>The schema and settings, and checking and applying changes to them.</summary>
    public const string Schema = "schema";

    /// <summary>Running text through the index's analysers.</summary>
    public const string Analysis = "analysis";

    /// <summary>Reading the index's storage: segments, terms, postings, documents and commits.</summary>
    public const string Inspector = "inspector";

    /// <summary>Refresh, commit and force merge.</summary>
    public const string Maintenance = "maintenance";

    /// <summary>Deleting the index.</summary>
    public const string Delete = "delete";

    /// <summary>Every section, in display order.</summary>
    public static IReadOnlyList<string> All { get; } = [Overview, Documents, Search, Schema, Analysis, Inspector, Maintenance, Delete];

    /// <summary>Returns the known section matching the URL segment, or the overview.</summary>
    public static string Normalise(string? segment) =>
        All.FirstOrDefault(section => string.Equals(section, segment, StringComparison.OrdinalIgnoreCase)) ?? Overview;
}
