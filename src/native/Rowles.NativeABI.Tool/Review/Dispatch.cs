using System.Reflection;

namespace Rowles.NativeABI.Tool.Review;

// Index possible implementations for virtual calls inside the review scope.
// IDisposable also matters because the common handle release code calls it.
internal sealed class Dispatch(HashSet<Assembly> scope)
{
    private readonly Type[] candidates = scope.SelectMany(a => a.GetTypes())
        .Where(t => !t.IsAbstract && !t.ContainsGenericParameters).ToArray();
    private readonly Dictionary<MethodInfo, HashSet<MethodInfo>> slots = new();

    internal void Include(MethodInfo method, HashSet<MethodBase> edges)
    {
        if (!method.IsVirtual || method.IsFinal || method.DeclaringType is not { } owner ||
            (!scope.Contains(owner.Assembly) && owner != typeof(IDisposable))) return;
        if (!slots.TryGetValue(method, out var targets))
        {
            targets = [];
            slots.Add(method, targets);
            foreach (var type in candidates)
            {
                if (!owner.IsAssignableFrom(type)) continue;
                if (owner.IsInterface)
                {
                    var map = type.GetInterfaceMap(owner);
                    int index = Array.IndexOf(map.InterfaceMethods, method);
                    if (index >= 0 && map.TargetMethods[index] is { } target) targets.Add(target);
                }
                else
                {
                    foreach (var implementation in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                        if (implementation.IsVirtual && implementation.GetBaseDefinition() == method.GetBaseDefinition())
                            targets.Add(implementation);
                }
            }
        }
        edges.UnionWith(targets);
    }
}
