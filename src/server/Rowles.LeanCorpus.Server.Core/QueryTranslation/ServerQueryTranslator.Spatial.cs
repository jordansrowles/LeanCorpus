using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.QueryTranslation;

internal static partial class ServerQueryTranslator
{
    private sealed partial class QueryCompilationContext
    {
        // Query shapes are parsed once during validation, within the point budget, and reused by compilation.
        private readonly Dictionary<GeoShapeQueryDefinition, IGeoGeometry> _shapes = new(ReferenceEqualityComparer.Instance);

        #region Validation

        private bool ValidateSpatial(QueryDefinition definition)
        {
            switch (definition)
            {
                case GeoDistanceQueryDefinition distance:
                    RequireSpatialField(distance.Field, IndexFieldType.GeoPoint);
                    RequirePoint(distance.Latitude, distance.Longitude);
                    if (!double.IsFinite(distance.DistanceMetres) || distance.DistanceMetres <= 0)
                        throw new QueryTranslationException("invalid_query", "Geo distance queries require a positive distance in metres.");
                    return true;

                case GeoBoundingBoxQueryDefinition box:
                    RequireSpatialField(box.Field, IndexFieldType.GeoPoint);
                    RequirePoint(box.Top, box.Left);
                    RequirePoint(box.Bottom, box.Right);
                    if (box.Bottom > box.Top)
                        throw new QueryTranslationException("invalid_query", "The bounding box bottom latitude is greater than its top latitude.");
                    return true;

                case GeoShapeQueryDefinition shape:
                    RequireSpatialField(shape.Field, IndexFieldType.GeoShape);
                    if (!Enum.IsDefined(shape.Relation))
                        throw new QueryTranslationException("invalid_query", $"'{shape.Relation}' is not a shape relation.");
                    if (!GeoJsonReader.TryRead(shape.Shape, options.MaximumGeoShapePoints, out IGeoGeometry? geometry, out string error))
                        throw new QueryTranslationException(error.Contains("configured limit", StringComparison.Ordinal) ? "query_too_complex" : "invalid_query", error);
                    _shapes[shape] = geometry!;
                    return true;

                default:
                    return false;
            }
        }

        private void RequireSpatialField(string field, IndexFieldType type)
        {
            IndexFieldType actual = ResolveIndexedType(field);
            if (actual != type)
                throw new QueryTranslationException("invalid_query_field", $"Field '{field}' is {actual}; this query requires a {type} field.");
        }

        private static void RequirePoint(double latitude, double longitude)
        {
            if (!FieldValueCodec.TryCreatePoint(latitude, longitude, out _, out string error))
                throw new QueryTranslationException("invalid_query", error);
        }

        #endregion

        #region Compilation

        private Query? CompileSpatial(QueryDefinition definition) => definition switch
        {
            GeoDistanceQueryDefinition distance => new GeoDistanceQuery(distance.Field, distance.Latitude, distance.Longitude, distance.DistanceMetres),
            GeoBoundingBoxQueryDefinition box => new GeoBoundingBoxQuery(box.Field, minLat: box.Bottom, maxLat: box.Top, minLon: box.Left, maxLon: box.Right),
            GeoShapeQueryDefinition shape => new GeoShapeQuery(shape.Field, ToRelation(shape.Relation), _shapes[shape]),
            _ => null,
        };

        private static SpatialRelation ToRelation(GeoShapeRelation relation) => relation switch
        {
            GeoShapeRelation.Within => SpatialRelation.Within,
            GeoShapeRelation.Contains => SpatialRelation.Contains,
            GeoShapeRelation.Disjoint => SpatialRelation.Disjoint,
            _ => SpatialRelation.Intersects,
        };

        #endregion
    }
}
