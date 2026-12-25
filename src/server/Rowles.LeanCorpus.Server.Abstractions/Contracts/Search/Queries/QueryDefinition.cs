using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Base type for a search query without exposing engine query types.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(QueryStringDefinition), "queryString")]
[JsonDerivedType(typeof(TermQueryDefinition), "term")]
[JsonDerivedType(typeof(BooleanQueryDefinition), "boolean")]
[JsonDerivedType(typeof(PhraseQueryDefinition), "phrase")]
[JsonDerivedType(typeof(PrefixQueryDefinition), "prefix")]
[JsonDerivedType(typeof(WildcardQueryDefinition), "wildcard")]
[JsonDerivedType(typeof(RegexpQueryDefinition), "regexp")]
[JsonDerivedType(typeof(SpanNearQueryDefinition), "spanNear")]
[JsonDerivedType(typeof(VectorQueryDefinition), "vector")]
[JsonDerivedType(typeof(MatchAllQueryDefinition), "matchAll")]
[JsonDerivedType(typeof(MatchNoneQueryDefinition), "matchNone")]
[JsonDerivedType(typeof(MatchQueryDefinition), "match")]
[JsonDerivedType(typeof(MultiMatchQueryDefinition), "multiMatch")]
[JsonDerivedType(typeof(RangeQueryDefinition), "range")]
[JsonDerivedType(typeof(TermsQueryDefinition), "terms")]
[JsonDerivedType(typeof(ExistsQueryDefinition), "exists")]
[JsonDerivedType(typeof(FuzzyQueryDefinition), "fuzzy")]
[JsonDerivedType(typeof(DisMaxQueryDefinition), "disMax")]
[JsonDerivedType(typeof(ConstantScoreQueryDefinition), "constantScore")]
[JsonDerivedType(typeof(FunctionScoreQueryDefinition), "functionScore")]
[JsonDerivedType(typeof(MoreLikeThisQueryDefinition), "moreLikeThis")]
[JsonDerivedType(typeof(HybridQueryDefinition), "hybrid")]
[JsonDerivedType(typeof(IntervalsQueryDefinition), "intervals")]
[JsonDerivedType(typeof(GeoDistanceQueryDefinition), "geoDistance")]
[JsonDerivedType(typeof(GeoBoundingBoxQueryDefinition), "geoBoundingBox")]
[JsonDerivedType(typeof(GeoShapeQueryDefinition), "geoShape")]
public closed record class QueryDefinition;
