using System.Globalization;
using System.Text;
using Google.Protobuf;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc;

internal static partial class GrpcContractMapper
{
    #region Responses

    internal static V1.IndexSummary ToGrpc(IndexSummary value) => new()
    {
        IndexName = value.IndexName,
        IndexId = value.IndexId,
        SchemaHash = value.SchemaHash,
        DocumentCount = value.DocumentCount,
        CreatedUtc = value.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
    };

    internal static V1.SearchHit ToGrpc(SearchHit hit)
    {
        V1.SearchHit mapped = new()
        {
            DocumentId = hit.DocumentId,
            Score = hit.Score,
            DocumentJson = ToBytes(hit.Document),
            SortValuesJson = WriteCursor(hit.SortValues),
        };
        if (hit.Highlights is not null)
        {
            foreach ((string field, IReadOnlyList<string> fragments) in hit.Highlights)
            {
                V1.HighlightFragments value = new();
                value.Fragments.AddRange(fragments);
                mapped.Highlights.Add(field, value);
            }
        }
        return mapped;
    }

    internal static V1.AggregationResult ToGrpc(AggregationResult value)
    {
        V1.AggregationResult mapped = new() { Name = value.Name, Field = value.Field, Kind = ToGrpc(value.Kind), Count = value.Count };
        if (value.Min is { } min) mapped.Min = min;
        if (value.Max is { } max) mapped.Max = max;
        if (value.Sum is { } sum) mapped.Sum = sum;
        if (value.Average is { } average) mapped.Average = average;
        if (value.Cardinality is { } cardinality) mapped.Cardinality = cardinality;
        if (value.Buckets is not null)
            mapped.Buckets.AddRange(value.Buckets.Select(bucket => new V1.AggregationBucket { From = bucket.From, To = bucket.To, Count = bucket.Count }));
        if (value.Percentiles is not null)
            mapped.Percentiles.AddRange(value.Percentiles.Select(item => new V1.AggregationPercentile { Percentile = item.Percentile, Value = item.Value }));
        if (value.Bounds is { } bounds)
            mapped.Bounds = new V1.GeoBounds { Top = bounds.Top, Left = bounds.Left, Bottom = bounds.Bottom, Right = bounds.Right };
        if (value.Centroid is { } centroid)
            mapped.Centroid = new V1.GeoCoordinate { Latitude = centroid.Latitude, Longitude = centroid.Longitude };
        return mapped;
    }

    internal static V1.SearchSessionResponse ToGrpc(ResponseMetadata metadata, SearchSessionResponse value) => new()
    {
        Metadata = ToGrpc(metadata),
        SessionId = value.SessionId,
        IndexName = value.IndexName,
        CommitGeneration = value.CommitGeneration,
        ExpiresUtc = value.ExpiresUtc.ToString("O", CultureInfo.InvariantCulture),
    };

    internal static V1.SearchResponse ToGrpc(ResponseMetadata metadata, SearchResponse value)
    {
        V1.SearchResponse response = new()
        {
            Metadata = ToGrpc(metadata),
            TotalHits = value.TotalHits,
            TotalHitsRelation = value.TotalHitsRelation.ToString(),
            ScoringModel = value.ScoringModel.ToString(),
            ShardsTotal = value.Shards.Total,
            ShardsSuccessful = value.Shards.Successful,
            ShardsFailed = value.Shards.Failed,
            ShardsSkipped = value.Shards.Skipped,
            TookMilliseconds = value.Timing.TookMilliseconds,
            IsPartial = value.IsPartial,
            NextSearchAfterJson = WriteCursor(value.NextSearchAfter),
        };
        response.Hits.AddRange(value.Hits.Select(ToGrpc));
        if (value.Facets is not null)
        {
            response.Facets.AddRange(value.Facets.Select(facet =>
            {
                V1.FacetResult mapped = new() { Name = facet.Name, Completeness = facet.Completeness.ToString() };
                mapped.Buckets.AddRange(facet.Buckets.Select(bucket => new V1.FacetBucket { Key = bucket.Key, Count = bucket.Count }));
                return mapped;
            }));
        }
        if (value.Aggregations is not null)
            response.Aggregations.AddRange(value.Aggregations.Select(ToGrpc));
        return response;
    }

    internal static V1.ExplainNode ToGrpc(ExplainResponse value)
    {
        V1.ExplainNode result = new() { IsMatch = value.IsMatch, Description = value.Description };
        if (value.Score is float score)
            result.Score = score;
        if (value.Details is not null)
            result.Details.AddRange(value.Details.Select(ToGrpc));
        return result;
    }

    internal static V1.MaintenanceResponse ToGrpc(ResponseMetadata metadata, IndexMaintenanceResponse value) => new()
    {
        Metadata = ToGrpc(metadata),
        IndexName = value.IndexName,
        Operation = value.Operation,
        CommitGeneration = value.CommitGeneration,
        SegmentsBefore = value.SegmentsBefore,
        SegmentsAfter = value.SegmentsAfter,
        MergedSegments = value.MergedSegments,
        ElapsedMilliseconds = value.ElapsedMilliseconds,
    };

    internal static V1.InspectionResponse ToGrpc(ResponseMetadata metadata, InspectionResponse value)
    {
        V1.InspectionResponse response = new()
        {
            Metadata = ToGrpc(metadata),
            Resource = value.Resource.ToString(),
            DataJson = ByteString.CopyFrom(Encoding.UTF8.GetBytes(value.Data.GetRawText())),
            IsTruncated = value.IsTruncated,
        };
        if (value.MetadataEpoch is long epoch)
            response.MetadataEpoch = epoch;
        return response;
    }

    internal static V1.HealthResponse ToGrpc(ResponseMetadata metadata, HealthResponse value)
    {
        V1.HealthResponse response = new()
        {
            Metadata = ToGrpc(metadata),
            IsHealthy = value.IsHealthy,
            Status = value.Status,
            ObservedUtc = value.ObservedUtc.ToString("O", CultureInfo.InvariantCulture),
            Reason = value.Reason ?? string.Empty,
        };
        if (value.Indices is not null)
        {
            response.Indices.AddRange(value.Indices.Select(index => new V1.IndexHealthSummary
            {
                IndexName = index.IndexName,
                IndexId = index.IndexId,
                Mode = index.Mode,
                VisibleGeneration = index.VisibleGeneration,
                DurableGeneration = index.DurableGeneration,
                PendingOperations = index.PendingOperations,
                LastSuccessfulCommitUtc = index.LastSuccessfulCommitUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                LastCommitError = index.LastCommitError ?? string.Empty,
                ConsecutiveCommitFailures = index.ConsecutiveCommitFailures,
                ActiveSnapshotLeases = index.ActiveSnapshotLeases,
                IsInstalling = index.IsInstalling,
                IsUsable = index.IsUsable,
                IsDegraded = index.IsDegraded,
                LastInstallError = index.LastInstallError ?? string.Empty,
            }));
        }
        return response;
    }

    internal static V1.ReadinessResponse ToGrpc(ResponseMetadata metadata, ReadinessResponse value) => new()
    {
        Metadata = ToGrpc(metadata),
        IsReady = value.IsReady,
        Status = value.Status,
        ObservedUtc = value.ObservedUtc.ToString("O", CultureInfo.InvariantCulture),
        Reason = value.Reason ?? string.Empty,
    };

    #endregion
}
