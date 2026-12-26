#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>Projects a managed type: constructors, properties and methods become exports with no code here.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class NativeProjectAttribute(Type type, string name) : Attribute
{
    public Type Type => type;
    public string Name => name;
    /// <summary>Limits the projection to these members; "new" means constructors.</summary>
    public string[]? Only { get; set; }
    /// <summary>The function that must be used to release this type instead of the general free.</summary>
    public string? ClosedBy { get; set; }
}
