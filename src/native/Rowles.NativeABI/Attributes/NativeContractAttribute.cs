#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>Review the disposal policy for a handle result, or record a behavioural contract for an export.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class NativeContractAttribute(string symbol) : Attribute
{
    public string Symbol => symbol;
    public bool Owns { get; set; }
    public string? Meaning { get; set; }
}
