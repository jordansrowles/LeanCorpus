using System.Reflection;

// Classifies every public member of an assembly by what crossing a C ABI would need.
// Usage: ApiSurvey <assembly.dll> [output-directory]
var assembly = Assembly.LoadFrom(Path.GetFullPath(args[0]));
var types = assembly.GetExportedTypes();

// Worst cost wins: a member is only as easy as its hardest parameter.
string[] order =
[
    "direct", "string", "span-or-array", "handle", "collection", "nullable-or-tuple",
    "callback", "async", "stream-of", "generic", "byref-like"
];

string Classify(Type t, bool isReturn)
{
    if (t.IsByRef) t = t.GetElementType()!;
    if (t.IsGenericParameter) return "generic";
    if (t == typeof(void) || t.IsPrimitive || t.IsEnum) return "direct";
    if (t == typeof(string)) return "string";
    if (t.IsArray)
    {
        var e = t.GetElementType()!;
        return e.IsPrimitive || e.IsEnum ? "span-or-array" : "collection";
    }
    if (t.IsGenericType)
    {
        var d = t.GetGenericTypeDefinition();
        var n = d.FullName ?? d.Name;
        if (n is "System.Span`1" or "System.ReadOnlySpan`1" or "System.Memory`1" or "System.ReadOnlyMemory`1")
        {
            var e = t.GetGenericArguments()[0];
            return e.IsPrimitive ? "span-or-array" : "collection";
        }
        if (n.StartsWith("System.Threading.Tasks.", StringComparison.Ordinal)) return "async";
        if (n == "System.Collections.Generic.IAsyncEnumerable`1") return "async";
        if (n == "System.Collections.Generic.IEnumerable`1" && !isReturn) return "collection";
        if (n is "System.Collections.Generic.IEnumerable`1" or "System.Collections.Generic.IEnumerator`1") return "stream-of";
        if (n.StartsWith("System.Collections.", StringComparison.Ordinal)) return "collection";
        if (n.StartsWith("System.Nullable", StringComparison.Ordinal) || n.StartsWith("System.ValueTuple", StringComparison.Ordinal)) return "nullable-or-tuple";
        if (typeof(Delegate).IsAssignableFrom(t)) return "callback";
        return t.ContainsGenericParameters ? "generic" : "handle";
    }
    if (typeof(Delegate).IsAssignableFrom(t)) return "callback";
    if (t.FullName is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask") return "async";
    if (t.IsByRefLike) return "byref-like";
    return "handle";
}

var members = new List<(Type Type, string Member, string Kind, string Cost, bool Obsolete)>();
foreach (var type in types)
{
    if (typeof(Delegate).IsAssignableFrom(type) || type.IsEnum) continue;
    const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    foreach (var m in type.GetMembers(flags))
    {
        ParameterInfo[] ps; Type? ret; string kind;
        switch (m)
        {
            case ConstructorInfo c: ps = c.GetParameters(); ret = null; kind = "constructor"; break;
            case MethodInfo mi:
                // Compiler-generated record and accessor noise is not API a C caller would want.
                if (mi.IsSpecialName && !mi.Name.StartsWith("get_", StringComparison.Ordinal) && !mi.Name.StartsWith("set_", StringComparison.Ordinal)) continue;
                if (mi.GetBaseDefinition().DeclaringType == typeof(object) || mi.Name is "Equals" or "GetHashCode" or "ToString" or "Deconstruct" or "<Clone>$" or "PrintMembers") continue;
                ps = mi.GetParameters(); ret = mi.ReturnType;
                kind = mi.IsSpecialName ? "accessor" : "method"; break;
            case FieldInfo f: ps = []; ret = f.FieldType; kind = "field"; break;
            default: continue;
        }
        var costs = ps.Select(p => Classify(p.ParameterType, false)).ToList();
        if (ret is not null) costs.Add(Classify(ret, true));
        if (m is MethodInfo { IsGenericMethodDefinition: true } || type.ContainsGenericParameters) costs.Add("generic");
        if (type.IsByRefLike) costs.Add("byref-like");
        var worst = costs.Count == 0 ? "direct" : costs.MaxBy(c => Array.IndexOf(order, c))!;
        var obsolete = m.IsDefined(typeof(ObsoleteAttribute)) || type.IsDefined(typeof(ObsoleteAttribute));
        members.Add((type, m.ToString() ?? m.Name, kind, worst, obsolete));
    }
}

Console.WriteLine($"assembly {assembly.GetName().Name} {assembly.GetName().Version}");
Console.WriteLine($"public types {types.Length}: classes {types.Count(t => t.IsClass && !typeof(Delegate).IsAssignableFrom(t))}, structs {types.Count(t => t.IsValueType && !t.IsEnum)}, enums {types.Count(t => t.IsEnum)}, interfaces {types.Count(t => t.IsInterface)}, delegates {types.Count(t => typeof(Delegate).IsAssignableFrom(t))}");
Console.WriteLine($"members {members.Count}: " + string.Join(", ", members.GroupBy(m => m.Kind).Select(g => $"{g.Key} {g.Count()}")));
Console.WriteLine();
Console.WriteLine("hardest thing in the signature    members   share");
foreach (var c in order)
{
    var n = members.Count(m => m.Cost == c);
    Console.WriteLine($"{c,-32} {n,8} {100.0 * n / members.Count,6:F1}%");
}
Console.WriteLine();
Console.WriteLine("members by namespace area");
foreach (var g in members.GroupBy(m => string.Join('.', (m.Type.Namespace ?? "").Split('.').Skip(2).Take(1).DefaultIfEmpty("(root)"))).OrderByDescending(g => g.Count()))
    Console.WriteLine($"{g.Key,-24} {g.Count(),6} members {g.Select(m => m.Type).Distinct().Count(),5} types");
Console.WriteLine();
var overloads = members.Where(m => m.Kind is "method" or "constructor")
    .GroupBy(m => (m.Type, Name: m.Member.Split('(')[0].Split(' ')[^1])).Where(g => g.Count() > 1).ToList();
Console.WriteLine($"overload groups that need invented C names: {overloads.Count} covering {overloads.Sum(g => g.Count())} members");
var subclassable = types.Where(t => t.IsClass && !t.IsSealed && t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Any(c => c.IsPublic || c.IsFamily || c.IsFamilyOrAssembly)
    && t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Any(m => m.IsVirtual && !m.IsFinal && (m.IsPublic || m.IsFamily) && m.GetBaseDefinition().DeclaringType != typeof(object))).ToList();
Console.WriteLine($"extension points (interfaces {types.Count(t => t.IsInterface)}, overridable classes {subclassable.Count}) that C can only reach through callbacks");
if (args.Length > 1)
{
    Directory.CreateDirectory(args[1]);
    File.WriteAllLines(Path.Combine(args[1], "members.tsv"), members.Select(m => $"{m.Type.FullName}\t{m.Kind}\t{m.Cost}\t{m.Member}").Prepend("type\tkind\tcost\tmember"));
}
