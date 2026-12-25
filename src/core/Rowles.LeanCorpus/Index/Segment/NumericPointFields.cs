namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// Names the point tree entry that holds the earlier values of a repeated numeric field (ADR065). The field's own
/// entry keeps one point per document, the last value added.
/// </summary>
internal static class NumericPointFields
{
    /// <summary>Separator that field names cannot contain, so a companion cannot collide with a user field.</summary>
    private const string Separator = "\u001Fvalues";

    /// <summary>Returns the companion entry name for <paramref name="field"/>.</summary>
    internal static string Companion(string field) => field + Separator;
}
