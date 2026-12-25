namespace Rowles.LeanCorpus.Diagnostics;

internal sealed class SlowQueryEntry
{
    public DateTime Timestamp { get; init; }
    public string QueryType { get; init; } = string.Empty;
    public string Query { get; init; } = string.Empty;
    public double ElapsedMs { get; init; }
    public int TotalHits { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Explanation { get; init; }
}
