using System.Reflection;

namespace Rowles.NativeABI.Tool.Review;

internal sealed class MethodNode
{
    public readonly HashSet<MethodBase> Direct = [];
    public readonly HashSet<MethodBase> Possible = [];
    public readonly SortedDictionary<string, bool> ViaDispatch = new(StringComparer.Ordinal);
    public readonly HashSet<string> Unresolved = [];
    public string Hash = "";
}
