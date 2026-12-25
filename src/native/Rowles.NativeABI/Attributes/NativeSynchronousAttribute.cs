#nullable enable
using System;

namespace Rowles.NativeABI.Attributes;

/// <summary>The method calls this delegate synchronously and never retains it.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
internal sealed class NativeSynchronousAttribute : Attribute;
