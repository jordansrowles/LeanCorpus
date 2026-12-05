using System.Text.Json;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches geo-shape values by their spatial relation to a query shape.</summary>
/// <param name="Field">The geo-shape field.</param>
/// <param name="Shape">The query shape as a GeoJSON geometry object.</param>
/// <param name="Relation">The required relation.</param>
public sealed record GeoShapeQueryDefinition(string Field, JsonElement Shape, GeoShapeRelation Relation = GeoShapeRelation.Intersects) : QueryDefinition;
