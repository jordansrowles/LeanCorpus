namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>A latitude and longitude bounding box.</summary>
public sealed record GeoBounds(double Top, double Left, double Bottom, double Right);
