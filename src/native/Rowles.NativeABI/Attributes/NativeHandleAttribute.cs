#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>Gives a type of this project an opaque C handle type.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class NativeHandleAttribute(string name) : Attribute
{
    public string Name => name;
}
