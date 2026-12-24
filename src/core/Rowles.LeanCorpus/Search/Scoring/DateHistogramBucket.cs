namespace Rowles.LeanCorpus.Search.Scoring;

/// <summary>A UTC date histogram bucket with lower-inclusive and upper-exclusive boundaries.</summary>
/// <remarks>The last bucket there can be ends with the last millisecond of the year 9999, and includes it.</remarks>
public sealed record DateHistogramBucket(DateTimeOffset Start, DateTimeOffset End, int Count)
{
    /// <summary>Gets the lower-inclusive start as UTC Unix milliseconds.</summary>
    public long StartUnixMilliseconds => Start.ToUnixTimeMilliseconds();

    /// <summary>Gets the upper-exclusive end as UTC Unix milliseconds.</summary>
    public long EndUnixMilliseconds => End.ToUnixTimeMilliseconds();
}
