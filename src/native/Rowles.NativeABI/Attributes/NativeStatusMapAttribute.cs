#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>Reports an exception type under a status of its own (100 and up) or under a general one.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class NativeStatusMapAttribute(Type exception, int status, string? name = null) : Attribute
{
    public Type Exception => exception;
    public int Status => status;
    public string? Name => name;
}
