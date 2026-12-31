namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>Result of an explicit index maintenance operation (commit or force merge).</summary>
/// <param name="IndexName">The index name.</param>
/// <param name="Operation">The operation name, <c>commit</c> or <c>forcemerge</c>.</param>
/// <param name="CommitGeneration">The visible commit generation after the operation.</param>
/// <param name="SegmentsBefore">Visible segment count before the operation.</param>
/// <param name="SegmentsAfter">Visible segment count after the operation.</param>
/// <param name="MergedSegments">Source segments consumed by the merge; zero for commit.</param>
/// <param name="ElapsedMilliseconds">Server-side elapsed time.</param>
public sealed record IndexMaintenanceResponse(
    string IndexName,
    string Operation,
    long CommitGeneration,
    int SegmentsBefore,
    int SegmentsAfter,
    int MergedSegments,
    double ElapsedMilliseconds);
