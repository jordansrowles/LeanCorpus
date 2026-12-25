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
        $"{member.Module.Assembly.GetName().Name}:{member.DeclaringType}::{member}";

    public static Dictionary<string, MethodInfo> Exports(Assembly library) =>
        library.GetType("Rowles.NativeABI.Runtime.NativeExports", true)!.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<UnmanagedCallersOnlyAttribute>()?.EntryPoint != null)
            .ToDictionary(m => m.GetCustomAttribute<UnmanagedCallersOnlyAttribute>()!.EntryPoint!);

    private sealed class Node
    {
        public readonly HashSet<MethodBase> Direct = [];
        public readonly HashSet<MethodBase> Possible = [];
        public readonly SortedDictionary<string, bool> ViaDispatch = new(StringComparer.Ordinal);
        public string Hash = "";
    }

    private sealed class Graph(HashSet<Assembly> scope)
    {
        public readonly Dictionary<MethodBase, Node> Bodies = [];
        private readonly Dispatch dispatch = new(scope);

        public void Visit(string symbol, MethodBase entry, SortedSet<int>? literals = null)
        {
            var pending = new Stack<(MethodBase Method, bool Indirect)>();
            pending.Push((entry, false));
            while (pending.TryPop(out var next))
            {
                var (method, indirect) = next;
                if (!scope.Contains(method.Module.Assembly)) continue;
                // Keep concrete arguments in the caller. Collapse inherited views onto one declaration.
                if (method.IsGenericMethod || method.DeclaringType?.IsGenericType == true || method.ReflectedType != method.DeclaringType)
                    method = method.Module.ResolveMethod(method.MetadataToken)!;
                if (!Bodies.TryGetValue(method, out var node))
                {
                    node = new Node();
                    node.Hash = Fingerprint(method, node, dispatch, literals);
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

    public static SortedDictionary<string, string> Capture(Assembly library, params Assembly[] dependencies)
    {
        var graph = new Graph(dependencies.Append(library).ToHashSet());
        var exports = Exports(library);
        if (exports.Count == 0) throw new InvalidDataException("No generated exports found.");
        foreach (var (symbol, entry) in exports) graph.Visit(symbol, entry);
        var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (method, node) in graph.Bodies)
        {
            var roots = node.ViaDispatch.Select(pair => pair.Value ? "?" + pair.Key : pair.Key);
            rows.Add(Name(method), node.Hash + "\t" + string.Join(",", roots));
        }
        return rows;
    }

    // Collect boundary hints from helpers in this assembly as well as the method itself.
    public static SortedSet<int> IntegerLiterals(MethodBase method)
    {
        var literals = new SortedSet<int>();
        new Graph([method.Module.Assembly]).Visit("probe", method, literals);
        return literals;
    }

    private static string Fingerprint(MethodBase method, Node node, Dispatch dispatch, SortedSet<int>? literals)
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
                    var member = method.Module.ResolveMember(input.ReadInt32(), types, args)!;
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

    public sealed record Change(string Kind, string Method, string[] Exports)
    {
        public override string ToString()
        {
            var direct = Exports.Where(e => !e.StartsWith('?')).ToArray();
            var possible = Exports.Where(e => e.StartsWith('?')).Select(e => e.Substring(1)).Except(direct).ToArray();
            return $"{Kind} {Method}" + (direct.Length == 0 ? "" : " affects " + string.Join(", ", direct))
                + (possible.Length == 0 ? "" : " may affect via dispatch " + string.Join(", ", possible));
        }
    }

    public static IEnumerable<Change> Changes(IDictionary<string, string> before, IDictionary<string, string> after)
    {
        foreach (var key in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            before.TryGetValue(key, out var previous);
            after.TryGetValue(key, out var current);
            if (previous == current) continue;
            var kind = previous == null ? "added" : current == null ? "removed" : "changed";
            var roots = new[] { previous, current }.OfType<string>().SelectMany(row => row.Split('\t')[1].Split(','));
            yield return new Change(kind, key, roots.Distinct().Order(StringComparer.Ordinal).ToArray());
        }
    }
}
