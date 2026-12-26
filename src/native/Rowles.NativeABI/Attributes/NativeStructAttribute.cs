#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>Copies a struct by value. A sized struct starts with its own size so fields can be appended later.</summary>
[AttributeUsage(AttributeTargets.Struct)]
internal sealed class NativeStructAttribute(string name) : Attribute
{
    public string Name => name;
    public bool Sized { get; set; }
}
