#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>Exports a static method under a fixed C name.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NativeExportAttribute(string symbol) : Attribute
{
    public string Symbol => symbol;
    /// <summary>The full name of a projected method this one is used instead of.</summary>
    public string? Replaces { get; set; }
}
