using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Rowles.NativeABI.Generator.Model;

namespace Rowles.NativeABI.Generator;

/// <summary>
/// Emits C exports from [NativeExport] methods and from types named in [assembly: NativeProject].
/// Symbols are pinned by native-abi.lock, keyed by the managed member rather than by declaration order.
/// </summary>
[Generator]
public sealed class NativeABIGenerator : IIncrementalGenerator
{
    private static DiagnosticDescriptor Rule(string id, string text, DiagnosticSeverity severity) => new DiagnosticDescriptor(id, text, text, "NativeABI", severity, true);
    private static readonly DiagnosticDescriptor Unsupported = Rule("NABI001", "'{0}' cannot be exported: {1}", DiagnosticSeverity.Error);
    private static readonly DiagnosticDescriptor NotBlittable = Rule("NABI002", "Struct '{0}' cannot cross the C boundary: field '{1}' has no fixed C layout", DiagnosticSeverity.Error);
    private static readonly DiagnosticDescriptor Removed = Rule("NABI003", "ABI break: '{0}' ({1}) is in the lock file but is no longer exported", DiagnosticSeverity.Error);
    private static readonly DiagnosticDescriptor Changed = Rule("NABI004", "ABI break: '{0}' was '{1}' and is now '{2}'", DiagnosticSeverity.Error);
    private static readonly DiagnosticDescriptor Added = Rule("NABI005", "{0} new exports are not in the lock file, for example '{1}'", DiagnosticSeverity.Warning);
    private static readonly DiagnosticDescriptor BadStruct = Rule("NABI007", "Struct '{0}' cannot be extended safely: {1}", DiagnosticSeverity.Error);
    private static readonly DiagnosticDescriptor TypeBroken = Rule("NABI008", "ABI break: '{0}': {1}", DiagnosticSeverity.Error);
    private static readonly DiagnosticDescriptor TypeGrew = Rule("NABI009", "'{0}' gained {1}; programs built earlier do not know it", DiagnosticSeverity.Warning);
    private static readonly DiagnosticDescriptor Renumbered = Rule("NABI010", "'{0}' was renumbered in C#; its C values stay as locked", DiagnosticSeverity.Warning);
    private static readonly DiagnosticDescriptor NoLibrary = Rule("NABI011", "Add [assembly: NativeLibrary(\"prefix\")]", DiagnosticSeverity.Error);
    private static readonly DiagnosticDescriptor Duplicate = Rule("NABI006", "Two members would export the C symbol '{0}'", DiagnosticSeverity.Error);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var locked = context.AdditionalTextsProvider.Where(f => f.Path.EndsWith("native-abi.lock", StringComparison.Ordinal))
            .Select((f, ct) => f.GetText(ct)?.ToString() ?? "").Collect();
        var outputs = context.CompilationProvider.Combine(locked).Select((pair, token) =>
        {
            token.ThrowIfCancellationRequested();
            var result = new Output();
            Run(result, pair.Left, pair.Right);
            return result;
        });
        foreach (var name in new[] { "NativeExports", "NativeEnums", "NativeHooks", "NativeABIText" })
        {
            var source = outputs.Select((output, _) => output.Files.TryGetValue(name, out var text) ? text : null)
                .WithTrackingName(name);
            context.RegisterSourceOutput(source, (c, text) =>
            {
                if (text != null) c.AddSource(name + ".g.cs", text);
            });
        }
        context.RegisterSourceOutput(outputs, (c, output) =>
        {
            foreach (var diagnostic in output.Diagnostics) c.ReportDiagnostic(diagnostic);
        });
    }

    private sealed class Output
    {
        public readonly Dictionary<string, string> Files = new Dictionary<string, string>();
        public readonly List<Diagnostic> Diagnostics = new List<Diagnostic>();
        public void ReportDiagnostic(Diagnostic diagnostic) => Diagnostics.Add(diagnostic);
    }

    private static void Run(Output context, Compilation compilation, ImmutableArray<string> lockTexts)
    {
        var library = (string)compilation.Assembly.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "NativeLibraryAttribute")?.ConstructorArguments[0].Value;
        if (library == null) { context.ReportDiagnostic(Diagnostic.Create(NoLibrary, null)); return; }
        if (!TypeMapper.Valid(library)) { context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, library, "invalid C prefix")); return; }
        var strip = compilation.Assembly.GetAttributes().First(a => a.AttributeClass?.Name == "NativeLibraryAttribute").NamedArguments.FirstOrDefault(x => x.Key == "Strip").Value.Value as string;
        string Named(object raw) => ((string)raw).Replace("~", library + "_");
        var closedBy = new List<(INamedTypeSymbol Type, string Function)>();
        var statuses = new List<(INamedTypeSymbol Type, int Status, string Name)>();
        var handles = new Dictionary<ITypeSymbol, string>(SymbolEqualityComparer.Default);
        var structs = new Dictionary<ITypeSymbol, (string, bool)>(SymbolEqualityComparer.Default);
        var projected = new List<(INamedTypeSymbol Type, string Name, ImmutableHashSet<string> Members)>();
        // Named types come first, so the whole-assembly form only adds the rest and lifts any member filter.
        var whole = compilation.Assembly.GetAttributes().Any(a => a.AttributeClass?.Name == "NativeProjectAssemblyAttribute");
        var undecided = compilation.Assembly.GetAttributes().Any(a => a.AttributeClass?.Name == "NativeProjectAssemblyAttribute" && a.NamedArguments.Any(x => x.Key == "SkipUndecided" && x.Value.Value is true));
        foreach (var a in compilation.Assembly.GetAttributes().OrderBy(a => a.AttributeClass?.Name == "NativeProjectAssemblyAttribute" ? 1 : 0))
        {
            if (a.AttributeClass?.Name == "NativeProjectAttribute")
            {
                var type = (INamedTypeSymbol)a.ConstructorArguments[0].Value;
                if (type.IsValueType && !type.IsReadOnly || type.IsUnboundGenericType)
                {
                    context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, type.Name, "use a closed reference type or readonly struct"));
                    continue;
                }
                var only = a.NamedArguments.FirstOrDefault(x => x.Key == "Only").Value;
                var members = !whole && only.Kind == TypedConstantKind.Array && !only.IsNull ? only.Values.Select(v => (string)v.Value).ToImmutableHashSet() : null;
                var name = Named(a.ConstructorArguments[1].Value);
                if (a.NamedArguments.FirstOrDefault(x => x.Key == "ClosedBy").Value.Value is string close) closedBy.Add((type, Named(close)));
                handles[type] = name;
                projected.Add((type, name, members));
            }
            else if (a.AttributeClass?.Name == "NativeStatusMapAttribute")
                statuses.Add(((INamedTypeSymbol)a.ConstructorArguments[0].Value, (int)a.ConstructorArguments[1].Value, (string)a.ConstructorArguments[2].Value));
            else if (a.AttributeClass?.Name == "NativeProjectAssemblyAttribute")
            {
                var except = a.NamedArguments.FirstOrDefault(x => x.Key == "Except").Value;
                var hidden = except.Kind == TypedConstantKind.Array && !except.IsNull ? except.Values.Select(v => (string)v.Value).ToList() : new List<string>();
                var anchor = (INamedTypeSymbol)a.ConstructorArguments[0].Value;
                var used = new HashSet<string>(handles.Values, StringComparer.Ordinal);
                foreach (var type in AllTypes(anchor.ContainingAssembly.GlobalNamespace).Where(t => !handles.ContainsKey(t)).OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal))
                {
                    var space = type.ContainingNamespace.ToDisplayString();
                    if (hidden.Any(x => space == x || space.StartsWith(x + ".", StringComparison.Ordinal))) continue;
                    if (type.IsValueType && !type.IsReadOnly || type.TypeKind == TypeKind.Enum || type.TypeKind == TypeKind.Delegate || type.IsGenericType || type.IsRefLikeType || type.IsStatic && type.GetMembers().Length == 0) continue;
                    if (typeof(Attribute).Name == type.BaseType?.Name || IsObsolete(type)) continue;
                    var name = library + "_" + TypeMapper.Snake(TypeMapper.Plain(type, strip));
                    if (!used.Add(name)) { name = library + "_" + TypeMapper.Snake(type.ContainingNamespace.Name) + "_" + TypeMapper.Snake(TypeMapper.Nested(type)); if (!used.Add(name)) continue; }
                    handles[type] = name;
                    projected.Add((type, name, null));
                }
            }
        }
        var written = new List<(IMethodSymbol Method, string Symbol)>();
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        var structTypes = new List<(INamedTypeSymbol Type, string Name)>();
        foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace, publicOnly: false))
        {
            var s = type.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "NativeStructAttribute");
            if (s != null)
            {
                var name = Named(s.ConstructorArguments[0].Value);
                structs[type] = (name, s.NamedArguments.Any(x => x.Key == "Sized" && (bool)x.Value.Value));
                structTypes.Add((type, name));
            }
            var h = type.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "NativeHandleAttribute");
            if (h != null) handles[type] = Named(h.ConstructorArguments[0].Value);
            foreach (var m in type.GetMembers().OfType<IMethodSymbol>())
            {
                var e = m.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "NativeExportAttribute");
                if (e != null) written.Add((m, Named(e.ConstructorArguments[0].Value)));
                if (e?.NamedArguments.FirstOrDefault(x => x.Key == "Replaces").Value.Value is string old) replaced.Add(old);
            }
        }

        var mapper = new TypeMapper(library, handles, structs) { RequireOwnership = !undecided, Strip = strip };
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols.Where(a => !a.Name.StartsWith("System", StringComparison.Ordinal) && !a.Name.StartsWith("Microsoft", StringComparison.Ordinal)).Concat(new[] { compilation.Assembly }))
            foreach (var type in AllTypes(assembly.GlobalNamespace, publicOnly: false).Where(TypeMapper.Disposes))
            {
                for (var t = type.BaseType; t != null; t = t.BaseType) mapper.DisposableBases.Add(t.OriginalDefinition);
                foreach (var i in type.AllInterfaces) mapper.DisposableBases.Add(i.OriginalDefinition);
            }
        foreach (var a in compilation.Assembly.GetAttributes().Where(x => x.AttributeClass?.Name == "NativeContractAttribute"))
        {
            var name = Named(a.ConstructorArguments[0].Value);
            if (mapper.Contracts.ContainsKey(name))
                context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, name, "duplicate contract"));
            mapper.Contracts[name] = (a.NamedArguments.FirstOrDefault(x => x.Key == "Owns").Value.Value as bool?,
                a.NamedArguments.FirstOrDefault(x => x.Key == "Meaning").Value.Value as string);
        }
        var exports = new List<Export>();
        var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var skippedMembers = new StringBuilder();
        int considered = 0;

        var lockByIdentity = new Dictionary<string, (string Symbol, string Signature)>(StringComparer.Ordinal);
        foreach (var line in string.Join("\n", lockTexts).Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            if (line.Trim().Length == 0) continue;
            if (parts.Length != 3 || lockByIdentity.ContainsKey(parts[1]) || !TypeMapper.Valid(parts[0]))
                context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, "native-abi.lock", "invalid or duplicate entry"));
            else lockByIdentity.Add(parts[1], (parts[0], parts[2]));
        }
        var taken = new HashSet<string>(lockByIdentity.Values.Select(v => v.Symbol).Concat(written.Select(w => w.Symbol)), StringComparer.Ordinal);

        foreach (var (method, symbol) in written.OrderBy(w => w.Symbol, StringComparer.Ordinal))
        {
            if (!method.IsStatic || method.IsGenericMethod || method.DeclaredAccessibility == Accessibility.Private)
            {
                context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, symbol, "expected an accessible static method"));
                continue;
            }
            var target = TypeMapper.Cs(method.ContainingType) + ".@" + method.Name;
            var reason = Build(mapper, method, null, symbol, "X:" + symbol, target + "({0})", owns: true, "written", exports);
            if (reason != null) context.ReportDiagnostic(Diagnostic.Create(Unsupported, method.Locations.FirstOrDefault(), symbol, reason));
        }

        // Name every candidate first: locked names win, then the shortest overload takes the plain name.
        foreach (var (type, prefix, only) in projected)
        {
            var candidates = Members(type, handles).Where(m => only == null || only.Contains(m is IMethodSymbol { MethodKind: MethodKind.Constructor } ? "new" : m.Name))
                .Where(m => !replaced.Contains(m.ContainingType.ToDisplayString() + "." + m.Name)).ToList();
            foreach (var group in candidates.GroupBy(m => BaseName(prefix, m)).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                foreach (var member in group.OrderBy(m => (m as IMethodSymbol)?.Parameters.Length ?? 0).ThenBy(m => m.GetDocumentationCommentId(), StringComparer.Ordinal))
                {
                    foreach (var (accessor, memberId) in Accessors(member))
                    {
                        considered++;
                        var identity = TypeMapper.Cs(type) + "|" + memberId;
                        var plain = member is IPropertySymbol && accessor.MethodKind == MethodKind.PropertySet ? prefix + "_set_" + TypeMapper.Snake(member.Name)
                            : member is IPropertySymbol ? prefix + "_get_" + TypeMapper.Snake(member.Name) : group.Key;
                        string symbol;
                        if (lockByIdentity.TryGetValue(identity, out var pinned)) symbol = pinned.Symbol;
                        else
                        {
                            symbol = plain;
                            // Overloads that differ only by type are all named by type; none may claim the plain name.
                            var twins = group.OfType<IMethodSymbol>().Where(o => o.Parameters.Select(x => x.Name).SequenceEqual(accessor.Parameters.Select(x => x.Name))).ToList();
                            if (member is IMethodSymbol && twins.Count > 1)
                                symbol = plain + string.Concat(accessor.Parameters.Where((x, i) => twins.Any(o => !SymbolEqualityComparer.Default.Equals(o.Parameters[i].Type, x.Type))).Select(x => "_" + TypeName(x.Type)));
                            if (taken.Contains(symbol)) symbol = plain + (accessor.Parameters.Length == 0 ? "_default" : "_with_") + string.Join("_", accessor.Parameters.Select(p => TypeMapper.Snake(p.Name)));
                            if (taken.Contains(symbol)) symbol = plain + "_from_" + string.Join("_", accessor.Parameters.Select(p => TypeMapper.Snake(p.Type.Name.Length == 0 ? "array" : p.Type.Name)));
                            if (taken.Contains(symbol)) { Count(skipped, "name clash"); continue; }
                        }
                        var reason = Project(mapper, type, prefix, member, accessor, symbol, identity, exports);
                        if (reason == "declare handle ownership" && mapper.RequireOwnership)
                            context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, symbol, reason));
                        if (reason != null) skippedMembers.Append(identity + "\t" + reason + "\n");
                        if (reason == null) taken.Add(symbol); else Count(skipped, reason.StartsWith("type outside", StringComparison.Ordinal) ? "type outside the ABI" : reason.StartsWith("collection of", StringComparison.Ordinal) ? "collection of unsupported type" : reason.StartsWith("optional", StringComparison.Ordinal) ? "optional of unsupported type" : reason.StartsWith("tuple with", StringComparison.Ordinal) ? "tuple with unsupported part" : reason);
                    }
                }
            }
        }

        if (!undecided)
            foreach (var unused in mapper.Contracts.Keys.Where(k => exports.All(e => e.Symbol != k)))
                context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, unused, "contract without an export"));

        // C has one namespace for functions and types.
        foreach (var name in exports.Select(e => e.Symbol).Concat(handles.Values).Concat(structTypes.Select(x => x.Name)).Concat(mapper.UsedEnums.Keys))
            if (!TypeMapper.Valid(name)) context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, name, "invalid C identifier"));
        foreach (var group in handles.Values.Concat(structTypes.Select(x => x.Name)).Concat(mapper.UsedEnums.Keys).GroupBy(n => n).Where(g => g.Count() > 1))
            context.ReportDiagnostic(Diagnostic.Create(Duplicate, null, group.Key));
        var typeNames = new HashSet<string>(mapper.UsedHandles.Concat(mapper.UsedEnums.Keys).Concat(structTypes.Select(x => x.Name)), StringComparer.Ordinal);
        foreach (var e in exports.Where(e => typeNames.Contains(e.Symbol))) context.ReportDiagnostic(Diagnostic.Create(Duplicate, null, e.Symbol));
        foreach (var g in exports.GroupBy(e => e.Symbol).Where(g => g.Count() > 1)) context.ReportDiagnostic(Diagnostic.Create(Duplicate, null, g.Key));
        var byIdentity = exports.GroupBy(e => e.Identity).ToDictionary(g => g.Key, g => g.First());
        foreach (var l in lockByIdentity.Where(x => !x.Key.StartsWith("T:", StringComparison.Ordinal) && !x.Key.StartsWith("S:", StringComparison.Ordinal)).OrderBy(l => l.Value.Symbol, StringComparer.Ordinal))
        {
            if (!byIdentity.TryGetValue(l.Key, out var e)) context.ReportDiagnostic(Diagnostic.Create(Removed, null, l.Value.Symbol, l.Key));
            else if (e.CSignature != l.Value.Signature) context.ReportDiagnostic(Diagnostic.Create(Changed, null, e.Symbol, l.Value.Signature, e.CSignature));
        }
        var added = exports.Where(e => !lockByIdentity.ContainsKey(e.Identity)).ToList();
        if (lockByIdentity.Count > 0 && added.Count > 0) context.ReportDiagnostic(Diagnostic.Create(Added, null, added.Count, added[0].Symbol));

        string Locked(string identity) => lockByIdentity.TryGetValue(identity, out var entry) ? entry.Signature : null;
        var layouts = structTypes.OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => StructContract.Create(x.Name, x.Type, structs[x.Type].Item2, mapper,
            f => context.ReportDiagnostic(Diagnostic.Create(NotBlittable, f.Locations.FirstOrDefault(), x.Name, f.Name)))).ToList();
        foreach (var layout in layouts)
        {
            var at = layout.Type.Locations.FirstOrDefault();
            if (layout.Flaw() is string flaw) context.ReportDiagnostic(Diagnostic.Create(BadStruct, at, layout.Name, flaw));
            if (!(Locked(layout.Identity) is string before) || before == layout.Signature) continue;
            if (layout.Break(before) is string broken) context.ReportDiagnostic(Diagnostic.Create(TypeBroken, at, layout.Name, broken));
            else context.ReportDiagnostic(Diagnostic.Create(TypeGrew, at, layout.Name, "fields at the end"));
        }
        var enums = mapper.UsedEnums.ToList().Select(pair =>
        {
            mapper.TryPlain(pair.Value.EnumUnderlyingType, out var c, out var cs);
            void Report(DiagnosticDescriptor rule, params object[] arguments) => context.ReportDiagnostic(Diagnostic.Create(rule, null, arguments));
            if (lockByIdentity.TryGetValue(pair.Value.GetDocumentationCommentId(), out var old) && old.Symbol != pair.Key) Report(TypeBroken, old.Symbol, "its C name is now " + pair.Key);
            var extra = pair.Key == library + "_status" ? statuses.Where(x => x.Name != null).Select(x => (x.Name, (decimal)x.Status)) : Enumerable.Empty<(string, decimal)>();
            var contract = EnumContract.Create(pair.Key, pair.Value, c, cs, extra, Locked(pair.Value.GetDocumentationCommentId()), w => Report(TypeBroken, pair.Key, w), w => Report(TypeGrew, pair.Key, w), () => Report(Renumbered, pair.Key));
            if (pair.Key == library + "_status" && contract.Translated) Report(TypeBroken, pair.Key, "status numbers must stay fixed");
            return contract;
        }).ToList();
        foreach (var gone in lockByIdentity.Where(l => l.Key.StartsWith("T:", StringComparison.Ordinal) && enums.All(e => e.Identity != l.Key) || l.Key.StartsWith("S:", StringComparison.Ordinal) && layouts.All(x => x.Identity != l.Key)))
            context.ReportDiagnostic(Diagnostic.Create(Removed, null, gone.Value.Symbol, gone.Key));

        foreach (var status in statuses)
            if (status.Name != null && (!TypeMapper.Valid(status.Name) || status.Status < 100))
                context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, status.Name, "named statuses start at 100"));
        var header = Header(library, mapper, layouts, enums, exports);
        const string preamble = "// <auto-generated/>\n#nullable disable\n#pragma warning disable\nnamespace Rowles.NativeABI.Runtime;\n";
        var cs = new StringBuilder("internal static unsafe class NativeExports\n{\n");
        foreach (var e in exports.OrderBy(e => e.Symbol, StringComparer.Ordinal)) cs.Append(e.CsCode);
        context.Files["NativeExports"] = preamble + cs + "}\n";
        cs.Clear().Append("internal static class NativeEnums\n{\n" + string.Concat(enums.Select(e => e.Conversions())) + "}\n\n");
        context.Files["NativeEnums"] = preamble + cs;
        cs.Clear().Append("internal static partial class NativeHooks\n{\n    public static partial int Classify(global::System.Exception exception) => exception switch { " + string.Concat(statuses.Select(x => TypeMapper.Cs(x.Type) + " => " + x.Status + ", ")) + "_ => 0 };\n");
        cs.Append("    public static partial string ClosedBy(object target) => target switch { " + string.Concat(closedBy.Select(x => TypeMapper.Cs(x.Type) + " => \"" + x.Function + "\", ")) + "_ => null };\n}\n\n");
        context.Files["NativeHooks"] = preamble + cs;
        cs.Clear().Append("internal static unsafe class NativeABIText\n{\n    /// <summary>Compares the layouts in the header with the ones .NET uses. Empty when they agree.</summary>\n    public static string VerifyLayouts()\n    {\n        var bad = \"\";\n" + string.Concat(layouts.Select(x => x.Verify())) + "        return bad;\n    }\n    public const string Header = ").Append(SymbolDisplay.FormatLiteral(header, true)).Append(";\n    public const string Lock = ")
          .Append(SymbolDisplay.FormatLiteral(string.Concat(enums.Select(e => e.Name + "\t" + e.Identity + "\t" + e.Signature + "\n").Concat(layouts.Select(x => x.Name + "\t" + x.Identity + "\t" + x.Signature + "\n"))
            .Concat(exports.OrderBy(e => e.Symbol, StringComparer.Ordinal).Select(e => e.Symbol + "\t" + e.Identity + "\t" + e.CSignature + "\n"))), true))
          .Append(";\n    public const string Skipped = ").Append(SymbolDisplay.FormatLiteral(skippedMembers.ToString(), true))
          .Append(";\n    public const string Report = ").Append(SymbolDisplay.FormatLiteral("written " + exports.Count(e => e.Origin == "written") + "\nprojected " + exports.Count(e => e.Origin == "projected") + " of " + considered + " members on " + projected.Count + " types\n"
            + string.Concat(skipped.OrderByDescending(s => s.Value).Select(s => "skipped " + s.Value + "\t" + s.Key + "\n")), true)).Append(";\n}\n");
        cs.Insert(cs.Length - 2, "    public const string Baseline = " + SymbolDisplay.FormatLiteral(lockTexts.FirstOrDefault() ?? "", true) + ";\n");
        context.Files["NativeABIText"] = preamble + cs;
    }

    private static void Count(IDictionary<string, int> d, string key) { d.TryGetValue(key, out var n); d[key] = n + 1; }
    private static bool IsObsolete(ISymbol s) => s.GetAttributes().Any(a => a.AttributeClass?.Name == "ObsoleteAttribute" || a.AttributeClass?.Name == "ExperimentalAttribute");

    private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceOrTypeSymbol root, bool publicOnly = true)
    {
        foreach (var m in root.GetMembers())
        {
            if (m is INamespaceSymbol ns) { foreach (var t in AllTypes(ns, publicOnly)) yield return t; }
            else if (m is INamedTypeSymbol t && (!publicOnly || t.DeclaredAccessibility == Accessibility.Public))
            {
                yield return t;
                foreach (var n in AllTypes(t, publicOnly)) yield return n;
            }
        }
    }

    private static IEnumerable<ISymbol> Members(INamedTypeSymbol type, Dictionary<ITypeSymbol, string> handles)
    {
        for (var t = type; t != null && t.SpecialType != SpecialType.System_Object && t.SpecialType != SpecialType.System_ValueType; t = t.BaseType)
        {
            if (t.IsStatic && t.TypeKind != TypeKind.Class) yield break;
            // A projected base type already exports its own members; the derived handle is accepted there.
            if (!SymbolEqualityComparer.Default.Equals(t, type) && handles.ContainsKey(t)) yield break;
            if (t.ContainingNamespace.ToDisplayString().StartsWith("System", StringComparison.Ordinal)) yield break;
            foreach (var m in t.GetMembers())
            {
                if (m.DeclaredAccessibility != Accessibility.Public || IsObsolete(m)) continue;
                if (m is IPropertySymbol p) { if (!p.IsIndexer && !p.IsOverride) yield return p; continue; }
                if (!(m is IMethodSymbol x) || x.IsOverride) continue;
                if (x.MethodKind == MethodKind.Constructor) { if (!type.IsAbstract && SymbolEqualityComparer.Default.Equals(t, type) && !(type.IsValueType && x.Parameters.Length == 0) && !(x.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(x.Parameters[0].Type, type))) yield return x; continue; }
                if (x.MethodKind != MethodKind.Ordinary || x.Name == "Equals" || x.Name == "Deconstruct" || x.Name == "Dispose" || x.Name == "DisposeAsync" || x.Name.StartsWith("<", StringComparison.Ordinal) || x.Name == "GetHashCode" || x.Name == "ToString" || x.Name == "PrintMembers") continue;
                yield return x;
            }
        }
    }

    private static string TypeName(ITypeSymbol t) => t is IArrayTypeSymbol a ? TypeName(a.ElementType) + "_array"
        : t is INamedTypeSymbol n && n.IsGenericType ? TypeMapper.Snake(n.Name) + "_" + string.Join("_", n.TypeArguments.Select(TypeName)) : TypeMapper.Snake(t.Name);

    private static string BaseName(string prefix, ISymbol m) => prefix + "_" + (m is IMethodSymbol { MethodKind: MethodKind.Constructor } ? "new" : TypeMapper.Snake(m.Name));

    private static bool HasRequired(INamedTypeSymbol t) => t != null && (t.GetMembers().Any(m => m is IPropertySymbol { IsRequired: true } || m is IFieldSymbol { IsRequired: true }) || HasRequired(t.BaseType));

    private static IEnumerable<(IMethodSymbol, string)> Accessors(ISymbol member)
    {
        if (member is IMethodSymbol m) { yield return (m, m.GetDocumentationCommentId()); yield break; }
        var p = (IPropertySymbol)member;
        if (p.GetMethod?.DeclaredAccessibility == Accessibility.Public) yield return (p.GetMethod, p.GetMethod.GetDocumentationCommentId());
        if (p.SetMethod?.DeclaredAccessibility == Accessibility.Public && !p.IsStatic && p.ContainingType.IsReferenceType) yield return (p.SetMethod, p.SetMethod.GetDocumentationCommentId());
    }

    private static string Project(TypeMapper mapper, INamedTypeSymbol type, string prefix, ISymbol member, IMethodSymbol accessor, string symbol, string identity, List<Export> exports)
    {
        var declaring = TypeMapper.Cs(accessor.ContainingType);
        var target = accessor.IsStatic ? declaring : "((" + declaring + ")self_)";
        var self = accessor.IsStatic || accessor.MethodKind == MethodKind.Constructor ? null : type;
        if (accessor.IsGenericMethod) return "generic";
        if (member is IPropertySymbol p)
        {
            if (accessor.MethodKind == MethodKind.PropertyGet)
                return Build(mapper, accessor, self, symbol, identity, target + ".@" + p.Name, owns: false, "projected", exports, member);
            if (accessor.IsInitOnly)
            {
                // Init-only options are still only mutable before use; the C caller sets them on a fresh object.
                var bridge = "init_" + symbol;
                var extra = "    [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = \"set_" + p.Name + "\")]\n    private static extern void " + bridge + "(" + TypeMapper.Cs(p.ContainingType) + " target, " + p.Type.ToDisplayString(TypeMapper.Full) + " value);\n";
                return Build(mapper, accessor, self, symbol, identity, bridge + "(self_, {0})", owns: true, "projected", exports, member, extra);
            }
            return Build(mapper, accessor, self, symbol, identity, target + ".@" + p.Name + " = {0}", owns: true, "projected", exports, member);
        }
        if (accessor.MethodKind == MethodKind.Constructor && HasRequired(type) && !accessor.GetAttributes().Any(a => a.AttributeClass?.Name == "SetsRequiredMembersAttribute")) return "required members";
        if (accessor.MethodKind == MethodKind.Constructor)
            return Build(mapper, accessor, null, symbol, identity, "new " + TypeMapper.Cs(type) + "({0})", owns: true, "projected", exports, member, "", type);
        return Build(mapper, accessor, self, symbol, identity, target + ".@" + accessor.Name + "({0})", owns: true, "projected", exports, member);
    }

    private static string Build(TypeMapper mapper, IMethodSymbol method, INamedTypeSymbol self, string symbol, string identity, string call, bool owns, string origin, List<Export> exports, ISymbol documented = null, string extra = "", ITypeSymbol returns = null)
    {
        if (!TypeMapper.Valid(symbol)) return "invalid C symbol";
        var native = new List<NativeParameter>();
        var before = new StringBuilder();
        if (self != null)
        {
            var reason = mapper.TryParameter(self, "handle", false, out var s);
            if (reason != null) return reason;
            s.Parameters[0].Name = "self";
            native.AddRange(s.Parameters);
            before.Append("        var self_ = global::Rowles.NativeABI.Runtime.NativeHandles.Get<" + TypeMapper.Cs(self) + ">(self, \"self\");\n");
        }
        var after = new StringBuilder();
        var first = "";
        var always = "";
        var arguments = new List<string>();
        foreach (var p in method.Parameters)
        {
            var reason = mapper.TryParameter(p, out var m);
            if (reason != null) return reason;
            native.AddRange(m.Parameters);
            if (m.Before.Length > 0) before.Append("        " + m.Before + "\n");
            after.Append(m.After);
            first += m.First.Length == 0 ? "" : "        " + m.First + "\n";
            always += m.Always;
            arguments.Add(p.RefKind == RefKind.None ? "(" + TypeMapper.Cs(p.Type) + ")(" + m.Argument + ")" : p.RefKind == RefKind.In ? "in " + m.Argument : m.Argument);
        }
        mapper.Contracts.TryGetValue(symbol, out var contract);
        if (contract.Owns.HasValue) owns = contract.Owns.Value;
        var why = mapper.TryReturn(returns ?? method.ReturnType, owns, new HashSet<string>(native.Select(n => n.Name)), out var r);
        if (why != null) return why;
        // Only ask where the answer matters. If the type becomes disposable later, this fails until someone decides.
        bool undecided = r.Handle && method.MethodKind != MethodKind.Constructor && !contract.Owns.HasValue;
        if (undecided && Handles(returns ?? method.ReturnType).Any(t => mapper.IsHandle(t) && mapper.CanDispose(t))) return "declare handle ownership";
        if (contract.Owns.HasValue && (!r.Handle || method.MethodKind == MethodKind.Constructor))
            return "ownership applies only to non-constructor handle results";
        var terms = new List<string>();
        if (r.Handle && !undecided) terms.Add(owns ? "owned" : "borrowed");
        if (contract.Meaning != null) terms.Add("meaning=" + SymbolDisplay.FormatLiteral(contract.Meaning, true));
        foreach (var p in method.Parameters)
        {
            if (p.Type.IsReferenceType) terms.Add(p.Name + (p.NullableAnnotation == NullableAnnotation.Annotated ? "=optional" : "=required"));
            if (p.HasExplicitDefaultValue)
                terms.Add(p.Name + "=" + (p.ExplicitDefaultValue == null ? "default" : SymbolDisplay.FormatPrimitive(p.ExplicitDefaultValue, true, false)));
            if (p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out) terms.Add(p.Name + "=" + p.RefKind + (p.GetAttributes().Any(a => a.AttributeClass?.Name == "NativeProgressAttribute") ? ", stored on failure too" : ""));
            if (p.Type.TypeKind == TypeKind.Delegate) terms.Add(p.Name + "=synchronous");
        }
        if (method.ReturnType.IsReferenceType) terms.Add(method.ReturnNullableAnnotation == NullableAnnotation.Annotated ? "nullable result" : "required result");
        var detail = string.Join(", ", terms);
        var seen = new HashSet<string>();
        foreach (var n in native.Concat(r.Parameters)) while (!seen.Add(n.Name)) return "parameter name clash";
        native.AddRange(r.Parameters);

        var csParameters = string.Join(", ", native.Select(n => n.CsType + " " + n.Name));
        var forward = string.Join(", ", native.Select(n => n.Name));
        var expression = string.Format(call.Replace("{0}", "\u0001"), new object[0]).Replace("\u0001", string.Join(", ", arguments));
        var isVoid = r.Parameters.Count == 0;
        // Handles read by the body are held until it returns, so freeing one on another thread cannot dispose it mid-call.
        var holds = native.Any(n => n.CsType == "nint" || n.CsType == "nint*");
        var work = "        " + (isVoid ? "" : "var returned_ = ") + expression + ";\n" + (isVoid ? "" : "        " + r.Store + "\n") + (after.Length == 0 ? "" : "        " + after + "\n");
        if (always.Length > 0) work = "        try\n        {\n" + work + "        }\n        finally { " + always + "}\n";
        // The export frame holds no buffers and never inlines the body: dotnet/runtime #136201 aborts the
        // process when the first call into the library lands in a frame with a stack cookie.
        var cs = extra
            + "    [global::System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = \"" + symbol + "\", CallConvs = [typeof(global::System.Runtime.CompilerServices.CallConvCdecl)])]\n"
            + "    public static int " + symbol + "(" + csParameters + (native.Count > 0 ? ", " : "") + "nint* error)\n    {\n"
            + "        if (error != null) *error = 0;\n        try { if (global::Rowles.NativeABI.Runtime.NativeProcess.Forked) return 14; } catch (global::System.Exception) { return 99; }\n        " + (holds ? "int mark = global::Rowles.NativeABI.Runtime.NativeHandles.Mark();\n        " : "") + "try { body_" + symbol + "(" + forward + "); return 0; }\n"
            + "        catch (global::System.Exception exception) { return global::Rowles.NativeABI.Runtime.NativeErrors.Capture(exception, error); }\n" + (holds ? "        finally { global::Rowles.NativeABI.Runtime.NativeHandles.Unpin(mark); }\n" : "") + "    }\n"
            + "    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]\n"
            + "    private static void body_" + symbol + "(" + csParameters + ")\n    {\n"
            + first + (r.Check.Length > 0 ? "        " + r.Check + "\n" : "") + before + work + "    }\n";
        var signature = "int32_t " + symbol + "(" + string.Concat(native.Select(n => (n.CType.Contains("$") ? n.CType.Replace("$", n.Name) : n.CType + " " + n.Name) + ", ")) + mapper.Prefix + "error** error)";
        exports.Add(new Export { Symbol = symbol, Identity = identity, CSignature = signature + (detail.Length == 0 ? "" : " | " + detail),
            CsCode = cs, Origin = origin, Header = Summary(documented ?? method)
            + (detail.Length == 0 ? "" : "/* " + detail.Replace("*/", "* /") + " */\n") + (mapper.Prefix + "api ").ToUpperInvariant() + signature + ";\n" });
        return null;
    }

    private static IEnumerable<ITypeSymbol> Handles(ITypeSymbol t) => t is INamedTypeSymbol { IsTupleType: true } tuple ? tuple.TupleElements.Select(e => e.Type) : new[] { t };

    private static string Summary(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml();
        if (string.IsNullOrEmpty(xml)) return "";
        try
        {
            var root = XElement.Parse(xml.StartsWith("<member", StringComparison.Ordinal) || xml.StartsWith("<doc", StringComparison.Ordinal) ? xml : "<doc>" + xml + "</doc>");
            var summary = root.Element("summary");
            if (summary == null) return "";
            foreach (var see in summary.Descendants().Where(e => e.Name == "see" || e.Name == "paramref").ToList())
                see.ReplaceWith((see.Attribute("cref")?.Value.Split('(')[0].Split('.', ':').Last()) ?? see.Attribute("name")?.Value ?? see.Attribute("langword")?.Value ?? "");
            var text = Regex.Replace(summary.Value, @"\s+", " ").Trim().Replace("*/", "* /");
            return text.Length == 0 ? "" : "/** " + text + " */\n";
        }
        catch (System.Xml.XmlException) { return ""; }
    }

    private static string Header(string library, TypeMapper mapper, List<StructContract> structs, List<EnumContract> enums, List<Export> exports)
    {
        var up = library.ToUpperInvariant();
        var h = new StringBuilder(("/* Generated from the managed API. Do not edit. */\n#ifndef ~NATIVE_H\n#define ~NATIVE_H\n\n#include <stdbool.h>\n#include <stddef.h>\n#include <stdint.h>\n\n#if UINTPTR_MAX != UINT64_MAX\n#error \"This library needs a 64-bit platform.\"\n#endif\n\n#if defined(_WIN32)\n#define ~API __declspec(dllimport)\n#else\n#define ~API\n#endif\n#ifdef __cplusplus\n#define ~ASSERT static_assert\nextern \"C\" {\n#else\n#define ~ASSERT _Static_assert\n#endif\n\n/** Pass as a string length when the text ends with a zero byte. */\n#define ~NTS SIZE_MAX\n\n").Replace("~", up + "_"));
        foreach (var name in mapper.UsedHandles.Concat(new[] { mapper.Prefix + "error", mapper.Prefix + "object" }).Distinct().OrderBy(n => n, StringComparer.Ordinal)) h.Append("typedef struct " + name + " " + name + ";\n");
        h.Append("\n");
        foreach (var e in enums) h.Append(Summary(e.Type)).Append(e.Header());
        foreach (var x in structs) h.Append(x.Header(up + "_ASSERT", Summary(x.Type)));
        foreach (var e in exports.OrderBy(e => e.Origin == "written" ? 0 : 1).ThenBy(e => e.Symbol, StringComparer.Ordinal)) h.Append(e.Header).Append('\n');
        h.Append("#ifdef __cplusplus\n}\n#endif\n#endif\n");
        return h.ToString();
    }
}
