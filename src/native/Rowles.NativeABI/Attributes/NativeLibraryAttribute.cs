#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>Names the library. The prefix starts every C name; "~" in the other attributes stands for it.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class NativeLibraryAttribute(string prefix) : Attribute
{
    public string Prefix => prefix;
    /// <summary>A word to leave out of C type names, normally the product name that the prefix already stands for.</summary>
    public string? Strip { get; set; }
}
