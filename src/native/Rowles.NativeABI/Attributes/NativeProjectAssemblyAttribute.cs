#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>Projects every public type of the assembly that contains <paramref name="anchor"/>.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class NativeProjectAssemblyAttribute(Type anchor) : Attribute
{
    public Type Anchor => anchor;
    /// <summary>Namespaces to leave out, with everything below them.</summary>
    public string[]? Except { get; set; }
    /// <summary>Leaves out results with no ownership decision instead of failing the build. For experiments only.</summary>
    public bool SkipUndecided { get; set; }
}
