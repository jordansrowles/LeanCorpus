namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches geo-point values within a distance of a centre point.</summary>
/// <param name="Field">The geo-point field.</param>
/// <param name="Latitude">The centre latitude, in degrees.</param>
/// <param name="Longitude">The centre longitude, in degrees.</param>
/// <param name="DistanceMetres">The radius, in metres.</param>
public sealed record GeoDistanceQueryDefinition(string Field, double Latitude, double Longitude, double DistanceMetres) : QueryDefinition;
