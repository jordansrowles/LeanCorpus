using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Rowles.NativeABI.Tool.Review;

// Offline only. Follow IL references and selected virtual calls inside the explicitly supplied assemblies.
// Hash each body once and retain the export names so a review can explain the warning.
public static class SemanticLock
{
    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields()
        .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(code => code.Value);

    private static string Name(MemberInfo member) =>
        $"{member.Module.Assembly.GetName().Name}:{member.DeclaringType}::{member}" +
        (member is MethodInfo { IsGenericMethod: true } method
            ? "<" + string.Join(",", method.GetGenericArguments().Select(t => t.ToString())) + ">" : "");

    public static Dictionary<string, MethodInfo> Exports(Assembly library) =>
        library.GetType("Rowles.NativeABI.Runtime.NativeExports", true)!.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<UnmanagedCallersOnlyAttribute>()?.EntryPoint != null)
            .ToDictionary(m => m.GetCustomAttribute<UnmanagedCallersOnlyAttribute>()!.EntryPoint!);

    public static Dictionary<string, string> Read(string path)
    {
        var rows = File.ReadLines(path).Select(line => line.Split('\t', 2))
            .ToDictionary(row => row[0], row => row.Length == 2 && row[1].Contains('\t')
                ? row[1] : throw new InvalidDataException("Invalid review row."), StringComparer.Ordinal);
        if (rows.Count == 0) throw new InvalidDataException("Empty review.");
        return rows;
    }

    public static SortedDictionary<string, string> Capture(Assembly library, params Assembly[] dependencies)
    {
        var scope = dependencies.Append(library).ToHashSet();
        var graph = new CallGraph(scope);
        var exports = Exports(library);
        if (exports.Count == 0) throw new InvalidDataException("No generated exports found.");
        foreach (var (symbol, entry) in exports) graph.Visit(symbol, entry);
        var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var assembly in scope)
        {
            var configuration = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
            var compiler = assembly.GetCustomAttribute<System.Runtime.Versioning.TargetPlatformAttribute>()?.PlatformName;
            var references = string.Join(",", assembly.GetReferencedAssemblies().Select(a => a.FullName).Order(StringComparer.Ordinal));
            var flags = assembly.GetCustomAttribute<System.Diagnostics.DebuggableAttribute>()?.DebuggingFlags;
            var framework = assembly.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName;
            rows.Add("scope " + assembly.GetName().Name, $"{assembly.FullName} {framework} {configuration} {flags} {compiler} {references}\t");
        }
        foreach (var (method, node) in graph.Bodies)
        {
            var roots = node.ViaDispatch.Select(pair => pair.Value ? "?" + pair.Key : pair.Key);
            foreach (var edge in node.Direct.Where(edge => !scope.Contains(edge.Module.Assembly)))
                rows["outside " + Name(method) + " -> " + Name(edge)] = "external\t" + string.Join(",", roots);
            foreach (var token in node.Unresolved)
                rows["unresolved " + Name(method) + " -> " + token] = "unknown\t" + string.Join(",", roots);
            rows.Add(Name(method), node.Hash + "\t" + string.Join(",", roots));
        }
        return rows;
    }

    // Collect boundary hints from helpers in this assembly as well as the method itself.
    public static SortedSet<int> IntegerLiterals(MethodBase method)
    {
        var literals = new SortedSet<int>();
        new CallGraph([method.Module.Assembly]).Visit("probe", method, literals);
        return literals;
    }

    internal static string Fingerprint(MethodBase method, MethodNode node, Dispatch dispatch, SortedSet<int>? literals)
    {
        var edges = node.Direct;
        if (method.DeclaringType?.TypeInitializer is { } init) edges.Add(init);
        if (method.GetCustomAttribute<StateMachineAttribute>() is { } state)
            foreach (var m in state.StateMachineType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (m.Name.EndsWith("MoveNext", StringComparison.Ordinal)) edges.Add(m);

        if (method.GetMethodBody() is not { } body) return "no-il";
        var types = method.DeclaringType?.GetGenericArguments();
        var args = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var il = body.GetILAsByteArray()!;
        IntegerExpression.Normalise(method, body, il);
        using var input = new BinaryReader(new MemoryStream(il));
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        writer.Write((int)method.Attributes);
        writer.Write((int)method.MethodImplementationFlags);
        writer.Write(body.InitLocals);
        writer.Write(body.LocalVariables.Count);
        foreach (var local in body.LocalVariables)
        {
            writer.Write(Name(local.LocalType));
            writer.Write(local.IsPinned);
        }
        writer.Write(body.ExceptionHandlingClauses.Count);
        foreach (var clause in body.ExceptionHandlingClauses)
        {
            writer.Write((int)clause.Flags);
            writer.Write(clause.TryOffset);
            writer.Write(clause.TryLength);
            writer.Write(clause.HandlerOffset);
            writer.Write(clause.HandlerLength);
            if (clause.Flags == ExceptionHandlingClauseOptions.Clause) writer.Write(Name(clause.CatchType!));
            if (clause.Flags == ExceptionHandlingClauseOptions.Filter) writer.Write(clause.FilterOffset);
        }

        while (input.BaseStream.Position < input.BaseStream.Length)
        {
            int first = input.ReadByte();
            var op = Codes[unchecked((short)(first == 0xfe ? 0xfe00 | input.ReadByte() : first))];
            if (literals != null && IntegerExpression.SmallConstant(op.Value) is int small) literals.Add(small);
            writer.Write(op.Value);
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.InlineString:
                    writer.Write(method.Module.ResolveString(input.ReadInt32()));
                    break;
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    int token = input.ReadInt32();
                    MemberInfo member;
                    try { member = method.Module.ResolveMember(token, types, args) ?? throw new MissingMemberException(); }
                    catch (Exception ex) when (ex is ArgumentException or TypeLoadException or MissingMemberException or FileNotFoundException)
                    {
                        node.Unresolved.Add($"{token:X8} {ex.GetType().Name}");
                        writer.Write(token);
                        break;
                    }
                    if (member is FieldInfo info) writer.Write((int)info.Attributes);
                    var layout = member as Type ?? member.DeclaringType;
                    if (layout is { IsValueType: true, IsPrimitive: false } && layout.StructLayoutAttribute is { } format)
                    {
                        writer.Write($"{format.Value} {format.Pack} {format.Size}");
                        foreach (var item in layout.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                            writer.Write($"{item} {item.GetCustomAttribute<FieldOffsetAttribute>()?.Value}");
                    }
                    writer.Write(Name(member));
                    if (member is MethodBase target) edges.Add(target);
                    if ((op == OpCodes.Callvirt || op == OpCodes.Ldvirtftn) && member is MethodInfo called)
                        dispatch.Include(called, node.Possible);
                    if (member is FieldInfo { IsStatic: true } field && field.DeclaringType?.TypeInitializer is { } ctor)
                        edges.Add(ctor);
                    break;
                case OperandType.InlineSig:
                    var signature = method.Module.ResolveSignature(input.ReadInt32());
                    writer.Write(signature.Length);
                    writer.Write(signature);
                    break;
                case OperandType.InlineSwitch:
                    int count = input.ReadInt32();
                    writer.Write(count);
                    writer.Write(input.ReadBytes(checked(count * 4)));
                    break;
                case OperandType.ShortInlineI:
                    var shortValue = input.ReadSByte();
                    if (op == OpCodes.Ldc_I4_S) literals?.Add(shortValue);
                    writer.Write(shortValue);
                    break;
                case OperandType.ShortInlineVar:
                case OperandType.ShortInlineBrTarget: writer.Write(input.ReadByte()); break;
                case OperandType.InlineVar: writer.Write(input.ReadUInt16()); break;
                case OperandType.InlineI:
                    int value = input.ReadInt32();
                    if (op == OpCodes.Ldc_I4) literals?.Add(value);
                    writer.Write(value);
                    break;
                case OperandType.ShortInlineR:
                case OperandType.InlineBrTarget: writer.Write(input.ReadInt32()); break;
                case OperandType.InlineI8:
                case OperandType.InlineR: writer.Write(input.ReadInt64()); break;
                default: throw new InvalidDataException($"Unsupported IL operand {op} in {method}");
            }
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }

    public static IEnumerable<BehaviourChange> Changes(IDictionary<string, string> before, IDictionary<string, string> after)
    {
        foreach (var key in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            before.TryGetValue(key, out var previous);
            after.TryGetValue(key, out var current);
            if (previous == current) continue;
            var kind = key.StartsWith("scope ", StringComparison.Ordinal) ? "configuration"
                : previous == null ? "reachable" : current == null ? "unreachable"
                : previous.Split('\t')[0] == current.Split('\t')[0] ? "reachability" : "implementation";
            var roots = new[] { previous, current }.OfType<string>().SelectMany(row => row.Split('\t')[1].Split(',', StringSplitOptions.RemoveEmptyEntries));
            yield return new BehaviourChange(kind, key, roots.Distinct().Order(StringComparer.Ordinal).ToArray());
        }
    }
}
