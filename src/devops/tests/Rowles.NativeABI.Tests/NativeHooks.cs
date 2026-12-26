namespace Rowles.NativeABI.Runtime;

internal static partial class NativeHooks
{
    internal static (int, int, int) AbiVersion => (0, 1, 0);
    internal const string ContractHash = "";
    internal const string LibraryVersion = "";
    public static partial int Classify(Exception exception) => 0;
    public static partial string? ClosedBy(object target) => null;
}
