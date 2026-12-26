namespace Rowles.NativeABI.Runtime;

internal static partial class NativeHooks
{
    public static partial int Classify(Exception exception) => 0;
    public static partial string? ClosedBy(object target) => null;
}
