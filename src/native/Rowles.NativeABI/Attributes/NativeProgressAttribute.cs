#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>Stores this out value even when the call fails, so a caller can see how far the work got.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
internal sealed class NativeProgressAttribute : Attribute;
