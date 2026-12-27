using System.Reflection;

namespace Rowles.NativeABI.Tool.Review;

internal sealed class CallGraph(HashSet<Assembly> scope)
{
    public readonly Dictionary<MethodBase, MethodNode> Bodies = [];
    private readonly Dictionary<(Module, int), int> instantiations = [];
    private readonly Dispatch dispatch = new(scope);

    public void Visit(string symbol, MethodBase entry, SortedSet<int>? literals = null)
    {
        var pending = new Stack<(MethodBase Method, bool Indirect)>();
        pending.Push((entry, false));
        while (pending.TryPop(out var next))
        {
            var (method, indirect) = next;
            if (!scope.Contains(method.Module.Assembly)) continue;
            // Collapse inherited views. Keep closed arguments when resolving interface calls.
            if (method.ReflectedType != method.DeclaringType)
                method = method.Module.ResolveMethod(method.MetadataToken)!;
            if (!Bodies.TryGetValue(method, out var node))
            {
                node = new MethodNode();
                var key = (method.Module, method.MetadataToken);
                // Recursive generic calls can construct ever deeper closed types.
                int count = instantiations.GetValueOrDefault(key);
                if (count >= 64)
                {
                    node.Hash = "unresolved";
                    node.Unresolved.Add("generic expansion limit");
                }
                else
                {
                    instantiations[key] = count + 1;
                    node.Hash = SemanticLock.Fingerprint(method, node, dispatch, literals);
                }
                Bodies.Add(method, node);
            }
            // If a direct path appears later, propagate the stronger evidence to descendants.
            if (node.ViaDispatch.TryGetValue(symbol, out bool previous) && (!previous || indirect)) continue;
            node.ViaDispatch[symbol] = indirect;
            // The end of any call can dispose an object that was freed meanwhile. That belongs to the free function,
            // which reaches the same code, so following it here would blame every export for every Dispose.
            if (method.Name == "Unpin" && method.DeclaringType?.FullName == "Rowles.NativeABI.Runtime.NativeHandles") continue;
            foreach (var edge in node.Possible) pending.Push((edge, true));
            foreach (var edge in node.Direct) pending.Push((edge, indirect));
        }
    }
}
