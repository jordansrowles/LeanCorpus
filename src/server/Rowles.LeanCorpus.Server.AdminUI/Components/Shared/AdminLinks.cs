namespace Rowles.LeanCorpus.Server.AdminUI.Components.Shared;

/// <summary>
/// Builds encoded links between Admin UI views under the host's prefix. Links are relative to the document base, so the
/// Admin UI keeps working when the host runs under a path base.
/// </summary>
internal static class AdminLinks
{
    internal static string Root(LeanCorpusAdminUIOptions options) => options.NormalisedPrefix;

    internal static string Index(LeanCorpusAdminUIOptions options, string indexName, string? section = null) =>
        Root(options) + "/" + Uri.EscapeDataString(indexName) + (string.IsNullOrEmpty(section) ? string.Empty : "/" + section);
}
