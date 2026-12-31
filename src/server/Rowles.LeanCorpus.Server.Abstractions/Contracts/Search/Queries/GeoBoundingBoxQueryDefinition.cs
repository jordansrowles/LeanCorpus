namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches geo-point values inside a latitude and longitude box.</summary>
/// <param name="Field">The geo-point field.</param>
/// <param name="Top">The northern latitude.</param>
/// <param name="Left">The western longitude.</param>
/// <param name="Bottom">The southern latitude.</param>
/// <param name="Right">The eastern longitude.</param>
public sealed record GeoBoundingBoxQueryDefinition(string Field, double Top, double Left, double Bottom, double Right) : QueryDefinition;
