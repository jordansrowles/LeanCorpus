#nullable enable
using System;

namespace Rowles.NativeABI.Runtime;

/// <summary>Filled in by the generator from the library's own attributes.</summary>
internal static partial class NativeHooks
{
    public static partial int Classify(Exception exception);
    public static partial string? ClosedBy(object target);
}
