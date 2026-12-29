using System;
using System.Collections.Generic;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Mapping.Attributes;

namespace Rowles.LeanCorpus.Tests.SourceGen.Models;

[LeanDocument]
public partial class Parcel
{
    [LeanString("id")] public string Id { get; init; } = "";
    [LeanString("tag")] public IReadOnlyList<string> Tags { get; init; } = [];
    [LeanString("alias")] public string[]? Aliases { get; init; }
    [LeanNumeric("sent", Encoding = LeanNumericEncoding.UnixSeconds)] public DateTimeOffset Sent { get; init; }
    [LeanNumeric("seen", Encoding = LeanNumericEncoding.UtcTicks)] public DateTimeOffset? Seen { get; init; }
    [LeanNumeric("day", Encoding = LeanNumericEncoding.DateOnlyDayNumber)] public DateOnly Day { get; init; }
    [LeanNumeric("weight")] public double Weight { get; init; }
    [LeanNumeric("count")] public ulong Count { get; init; }
    [LeanGeoPoint("place")] public LeanGeoLocation Place { get; init; }
    [LeanStored("label")] public byte[]? Label { get; init; }
}

#pragma warning disable LCGEN004 // A vector cannot be read back.
[LeanDocument]
public partial class Sketch
{
    [LeanVector("v", Dimension = 3)] public float[] Shape { get; init; } = [1, 2, 3];
}
