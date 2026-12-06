using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Base type for a positional rule in an intervals query.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(IntervalsMatchRule), "match")]
[JsonDerivedType(typeof(IntervalsAnyOfRule), "anyOf")]
[JsonDerivedType(typeof(IntervalsAllOfRule), "allOf")]
public closed record class IntervalsRule;
