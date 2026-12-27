using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Rowles.NativeABI.Contracts;
using Rowles.NativeABI.Generator.Model;
using static Rowles.NativeABI.Generator.Diagnostics;

namespace Rowles.NativeABI.Generator;

/// <summary>
/// Emits C exports from [NativeExport] methods and from types named in [assembly: NativeProject].
/// Symbols are pinned by native-abi.lock, keyed by the managed member rather than by declaration order.
/// </summary>
[Generator]
public sealed class NativeABIGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var locked = context.AdditionalTextsProvider.Combine(context.AnalyzerConfigOptionsProvider)
            .Where(pair => Path.GetFileName(pair.Left.Path) == "native-abi.lock" ||
                pair.Right.GetOptions(pair.Left).TryGetValue("build_metadata.AdditionalFiles.NativeABIContract", out var selected) && selected == "true")
            .Select((pair, ct) => pair.Left.GetText(ct)?.ToString() ?? "").Collect();
        var outputs = context.CompilationProvider.Combine(locked).Combine(context.AnalyzerConfigOptionsProvider).Select((pair, token) =>
        {
            token.ThrowIfCancellationRequested();
            var result = new GeneratorOutput();
            try { Run(result, pair.Left.Left, pair.Left.Right, pair.Right.GlobalOptions); }
            catch (InvalidDataException error)
            {
                result.ReportDiagnostic(Diagnostic.Create(Unsupported, null, "native-abi.lock", error.Message));
            }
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

    private static void Run(GeneratorOutput context, Compilation compilation, ImmutableArray<string> lockTexts, AnalyzerConfigOptions options)
    {
        if (lockTexts.Length > 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, "native-abi.lock", "multiple baselines"));
            return;
        }
        string Setting(string name) => options.TryGetValue("build_property." + name, out var value) ? value : "";
        bool strict = Setting("NativeABIRequireLock").Equals("true", StringComparison.OrdinalIgnoreCase);
        var mode = Setting("NativeABIMode");
        bool frozen = mode.Equals("Frozen", StringComparison.OrdinalIgnoreCase);
        if (!frozen && mode.Length != 0 && !mode.Equals("Discovery", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unknown NativeABIMode " + mode);
        var original = (lockTexts.FirstOrDefault() ?? "").Replace("\r\n", "\n");
        var baseline = frozen || original.StartsWith(Manifest.Marker, StringComparison.Ordinal) ? Manifest.Parse(original) : null;
        var approved = baseline?.Entries ?? new SortedDictionary<string, ContractEntry>(StringComparer.Ordinal);
        if (Setting("NativeABIExpectedLibraryVersion") is { Length: > 0 } release && release != Setting("Version"))
            throw new InvalidDataException("Unexpected library version " + Setting("Version"));
        if (baseline != null && Setting("NativeABIExpectedVersion") is { Length: > 0 } expected && baseline.Abi.ToString() != expected)
            throw new InvalidDataException("Unexpected ABI version " + baseline.Abi);
        if (!frozen && (Setting("NativeABIExpectedHash").Length > 0 || Setting("NativeABIExpectedVersion").Length > 0))
            throw new InvalidDataException("Release expectations require Frozen mode.");
        var selection = frozen ? new FrozenSelection(baseline) : null;
        var library = (string)compilation.Assembly.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeLibraryAttribute")?.ConstructorArguments[0].Value;
        if (library == null) { context.ReportDiagnostic(Diagnostic.Create(NoLibrary, null)); return; }
        if (!TypeMapper.Valid(library)) { context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, library, "invalid C prefix")); return; }
        if (baseline != null && baseline.Prefix != library) throw new InvalidDataException("Library prefix differs from manifest.");
        var strip = compilation.Assembly.GetAttributes().First(a => a.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeLibraryAttribute").NamedArguments.FirstOrDefault(x => x.Key == "Strip").Value.Value as string;
        string Named(object raw) => ((string)raw).Replace("~", library + "_");
        var closedBy = new List<(INamedTypeSymbol Type, string Function)>();
        var statuses = new List<(INamedTypeSymbol Type, int Status, string Name)>();
        var handles = new Dictionary<ITypeSymbol, string>(SymbolEqualityComparer.Default);
        var structs = new Dictionary<ITypeSymbol, (string, bool)>(SymbolEqualityComparer.Default);
        var projected = new List<(INamedTypeSymbol Type, string Name, ImmutableHashSet<string> Members)>();
        // Named types come first, so the whole-assembly form only adds the rest and lifts any member filter.
        var whole = compilation.Assembly.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeProjectAssemblyAttribute");
        var undecided = compilation.Assembly.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeProjectAssemblyAttribute" && a.NamedArguments.Any(x => x.Key == "SkipUndecided" && x.Value.Value is true));
        foreach (var a in compilation.Assembly.GetAttributes().OrderBy(a => a.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeProjectAssemblyAttribute" ? 1 : 0))
        {
            if (a.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeProjectAttribute")
            {
                var type = (INamedTypeSymbol)a.ConstructorArguments[0].Value;
                if (frozen && !selection.Includes(type)) continue;
                if (type.IsValueType && !type.IsReadOnly || type.IsUnboundGenericType || !CanBeArgument(type))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, type.Name, "use a closed reference type or readonly struct, and no interface with static abstract members"));
                    continue;
                }
                var only = a.NamedArguments.FirstOrDefault(x => x.Key == "Only").Value;
                var members = !frozen && !whole && only.Kind == TypedConstantKind.Array && !only.IsNull ? only.Values.Select(v => (string)v.Value).ToImmutableHashSet() : null;
                var name = Named(a.ConstructorArguments[1].Value);
                if (a.NamedArguments.FirstOrDefault(x => x.Key == "ClosedBy").Value.Value is string close) closedBy.Add((type, Named(close)));
                handles[type] = name;
                projected.Add((type, name, members));
            }
            else if (a.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeStatusMapAttribute")
                statuses.Add(((INamedTypeSymbol)a.ConstructorArguments[0].Value, (int)a.ConstructorArguments[1].Value, (string)a.ConstructorArguments[2].Value));
            else if (a.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeProjectAssemblyAttribute")
            {
                var except = a.NamedArguments.FirstOrDefault(x => x.Key == "Except").Value;
                var hidden = except.Kind == TypedConstantKind.Array && !except.IsNull ? except.Values.Select(v => (string)v.Value).ToList() : new List<string>();
                var anchor = (INamedTypeSymbol)a.ConstructorArguments[0].Value;
                var used = new HashSet<string>(handles.Values, StringComparer.Ordinal);
                foreach (var type in AllTypes(anchor.ContainingAssembly.GlobalNamespace).Where(t => !handles.ContainsKey(t)).OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal))
                {
                    if (frozen && !selection.Includes(type)) continue;
                    var space = type.ContainingNamespace.ToDisplayString();
                    if (hidden.Any(x => space == x || space.StartsWith(x + ".", StringComparison.Ordinal))) continue;
                    if (type.IsValueType && !type.IsReadOnly || type.TypeKind == TypeKind.Enum || type.TypeKind == TypeKind.Delegate || type.IsGenericType || type.IsRefLikeType || type.IsStatic && type.GetMembers().Length == 0) continue;
                    if (typeof(Attribute).Name == type.BaseType?.Name || IsObsolete(type) || !CanBeArgument(type)) continue;
                    var name = library + "_" + TypeMapper.Snake(TypeMapper.Plain(type, strip));
                    if (frozen) name = selection.Handle(type) ?? name;
                    if (!used.Add(name)) { name = library + "_" + TypeMapper.Snake(type.ContainingNamespace.Name) + "_" + TypeMapper.Snake(TypeMapper.Nested(type)); if (!used.Add(name)) continue; }
                    handles[type] = name;
                    projected.Add((type, name, null));
                }
            }
        }
        var written = new List<(IMethodSymbol Method, string Symbol)>();
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        var structTypes = new List<(INamedTypeSymbol Type, string Name)>();
        foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace, publicOnly: false))
        {
            var s = type.GetAttributes().FirstOrDefault(x => x.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeStructAttribute");
            if (s != null)
            {
                var name = Named(s.ConstructorArguments[0].Value);
                if (!frozen || approved.ContainsKey(name))
                {
                    structs[type] = (name, s.NamedArguments.Any(x => x.Key == "Sized" && (bool)x.Value.Value));
                    structTypes.Add((type, name));
                }
            }
            var h = type.GetAttributes().FirstOrDefault(x => x.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeHandleAttribute");
            if (h != null && (!frozen || selection.Handle(type) != null)) handles[type] = Named(h.ConstructorArguments[0].Value);
            foreach (var m in type.GetMembers().OfType<IMethodSymbol>())
            {
                var e = m.GetAttributes().FirstOrDefault(x => x.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeExportAttribute");
                if (e == null) continue;
                var symbol = Named(e.ConstructorArguments[0].Value);
                if (frozen && !selection.Includes(symbol, m)) continue;
                written.Add((m, symbol));
                if (e.NamedArguments.FirstOrDefault(x => x.Key == "Replaces").Value.Value is string old) replacements[symbol] = old;
            }
        }

        var mapper = new TypeMapper(library, handles, structs) { RequireOwnership = !undecided, Strip = strip };
        if (frozen)
            foreach (var entry in approved.Values.Where(e => e.Kind == "enum"))
                mapper.PinnedEnums[entry.Identity] = entry.Symbol;
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols.Where(a => !a.Name.StartsWith("System", StringComparison.Ordinal) && !a.Name.StartsWith("Microsoft", StringComparison.Ordinal)).Concat(new[] { compilation.Assembly }))
            foreach (var type in AllTypes(assembly.GlobalNamespace, publicOnly: false).Where(TypeMapper.Disposes))
            {
                for (var t = type.BaseType; t != null; t = t.BaseType) mapper.DisposableBases.Add(t.OriginalDefinition);
                foreach (var i in type.AllInterfaces) mapper.DisposableBases.Add(i.OriginalDefinition);
            }
        foreach (var a in compilation.Assembly.GetAttributes().Where(x => x.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeContractAttribute"))
        {
            var name = Named(a.ConstructorArguments[0].Value);
            if (frozen && !approved.ContainsKey(name)) continue;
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
        var rows = baseline == null ? original : string.Concat(baseline.Entries.Values.Where(e => e.Kind != "handle").Select(e => e.Legacy));
        foreach (var line in rows.Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            if (line.Trim().Length == 0) continue;
            if (parts.Length != 3 || parts[1].Length == 0 || parts[2].Length == 0 || lockByIdentity.ContainsKey(parts[1]) || !TypeMapper.Valid(parts[0]))
                context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, "native-abi.lock", "invalid or duplicate entry"));
            else lockByIdentity.Add(parts[1], (parts[0], parts[2]));
        }
        var taken = new HashSet<string>(lockByIdentity.Values.Select(v => v.Symbol).Concat(written.Select(w => w.Symbol)), StringComparer.Ordinal);

        var metadata = new List<Export>();
        var common = compilation.GetTypeByMetadataName("Rowles.NativeABI.Runtime.NativeCommon");
        foreach (var (name, suffix) in new[] { ("ContractHash", "_abi_contract_hash"), ("LibraryVersion", "_library_version") })
        {
            var method = common.GetMembers(name).OfType<IMethodSymbol>().Single();
            var symbol = library + suffix;
            var reason = ExportWriter.Build(mapper, method, null, symbol, "X:" + symbol, TypeMapper.Cs(common) + "." + name + "()", true, "written", metadata);
            if (reason != null) throw new InvalidDataException(reason);
        }
        if (frozen)
        {
            foreach (var item in metadata)
                if (!approved.TryGetValue(item.Symbol, out var entry) || entry.Kind != "runtime" || entry.Target != item.Target)
                    throw new InvalidDataException("Missing or conflicting runtime binding " + item.Symbol);
            exports.AddRange(metadata);
        }
        foreach (var (method, symbol) in written.OrderBy(w => w.Symbol, StringComparer.Ordinal))
        {
            if (!method.IsStatic || method.IsGenericMethod || method.DeclaredAccessibility == Accessibility.Private)
            {
                context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, symbol, "expected an accessible static method"));
                continue;
            }
            var target = TypeMapper.Cs(method.ContainingType) + ".@" + method.Name;
            var identity = "X:" + symbol;
            if (replacements.TryGetValue(symbol, out var previous))
            {
                var pinned = lockByIdentity.FirstOrDefault(row => row.Value.Symbol == symbol);
                if (pinned.Key != null && pinned.Key != identity)
                {
                    if (pinned.Key.Split('(')[0].EndsWith("|M:" + previous, StringComparison.Ordinal))
                        identity = pinned.Key;
                    else context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, symbol, "replacement does not match locked method"));
                }
            }
            var reason = ExportWriter.Build(mapper, method, null, symbol, identity, target + "({0})", owns: true, "written", exports);
            if (reason != null) context.ReportDiagnostic(Diagnostic.Create(Unsupported, method.Locations.FirstOrDefault(), symbol, reason));
        }

        // Name every candidate first: locked names win, then the shortest overload takes the plain name.
        foreach (var (type, prefix, only) in projected)
        {
            string Selection(ISymbol member) => member is IMethodSymbol { MethodKind: MethodKind.Constructor } ? "new" : member.Name;
            if (frozen && !selection.Projects(type)) continue;
            var available = Members(type, handles).Where(m => Accessors(m).Any()).ToList();
            if (only != null)
                foreach (var missing in only.Except(available.Select(Selection)).OrderBy(v => v, StringComparer.Ordinal))
                    context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, missing, "no public member selected"));
            var candidates = available.Where(m => only == null || only.Contains(Selection(m)))
                .Where(m => frozen ? Accessors(m).Any(a => selection.Approves(TypeMapper.Cs(type) + "|" + a.Item2)) : !Replaced(m)).ToList();

            bool Replaced(ISymbol member)
            {
                var key = TypeMapper.Cs(type) + "|" + member.GetDocumentationCommentId();
                if (lockByIdentity.TryGetValue(key, out var locked))
                    return replacements.ContainsKey(locked.Symbol);
                var name = member.ContainingType.ToDisplayString() + "." + member.Name;
                return replacements.Any(pair => pair.Value == name &&
                    !lockByIdentity.Any(row => row.Value.Symbol == pair.Key && row.Key.StartsWith("global::", StringComparison.Ordinal)));
            }
            foreach (var group in candidates.GroupBy(m => BaseName(prefix, m)).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                foreach (var member in group.OrderBy(m => (m as IMethodSymbol)?.Parameters.Length ?? 0).ThenBy(m => m.GetDocumentationCommentId(), StringComparer.Ordinal))
                {
                    foreach (var (accessor, memberId) in Accessors(member))
                    {
                        var identity = TypeMapper.Cs(type) + "|" + memberId;
                        if (frozen && !selection.Approves(identity, accessor)) continue;
                        considered++;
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
                            if (taken.Contains(symbol))
                            {
                                if (only != null) context.ReportDiagnostic(Diagnostic.Create(Duplicate, null, symbol));
                                Count(skipped, "name clash");
                                continue;
                            }
                        }
                        var reason = ExportWriter.Project(mapper, type, prefix, member, accessor, symbol, identity, exports);
                        if (reason != null && (only != null || reason == "declare handle ownership" && mapper.RequireOwnership))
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

        if (frozen)
        {
            closedBy.RemoveAll(rule => !mapper.UsedHandles.Contains(handles[rule.Type]));
            foreach (var key in handles.Where(pair => !mapper.UsedHandles.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
                handles.Remove(key);
        }
        // Both rules become a switch, and C# refuses a case that an earlier one for a base type already covers.
        closedBy = closedBy.OrderByDescending(rule => Depth(rule.Type)).ToList();
        var classified = statuses.OrderByDescending(rule => Depth(rule.Type)).ToList();

        // C has one namespace for functions and types.
        foreach (var name in exports.Select(e => e.Symbol).Concat(handles.Values).Concat(structTypes.Select(x => x.Name)).Concat(mapper.UsedEnums.Keys))
            if (!TypeMapper.Valid(name)) context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, name, "invalid C identifier"));
        foreach (var group in handles.Values.Concat(structTypes.Select(x => x.Name)).Concat(mapper.UsedEnums.Keys).GroupBy(n => n).Where(g => g.Count() > 1))
            context.ReportDiagnostic(Diagnostic.Create(Duplicate, null, group.Key));
        var typeNames = new HashSet<string>(mapper.UsedHandles.Concat(mapper.UsedEnums.Keys).Concat(structTypes.Select(x => x.Name)), StringComparer.Ordinal);
        foreach (var e in exports.Where(e => typeNames.Contains(e.Symbol))) context.ReportDiagnostic(Diagnostic.Create(Duplicate, null, e.Symbol));
        foreach (var g in exports.GroupBy(e => e.Symbol).Where(g => g.Count() > 1)) context.ReportDiagnostic(Diagnostic.Create(Duplicate, null, g.Key));
        foreach (var rule in closedBy)
            if (!exports.Any(export => export.Symbol == rule.Function))
                context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, rule.Function, "missing custom release export"));
        foreach (var export in exports)
        {
            if (baseline == null && export.Symbol == library + "_free")
                foreach (var rule in closedBy)
                    export.CSignature += " | close " + TypeMapper.Cs(rule.Type) + "=" + rule.Function;
            if (export.Symbol == library + "_error_status")
                foreach (var rule in statuses)
                    export.CSignature += " | catch " + TypeMapper.Cs(rule.Type) + "=" + rule.Status;
        }
        var candidatesByName = frozen || baseline == null ? exports.AsEnumerable() : exports.Concat(metadata);
        var byIdentity = candidatesByName.GroupBy(e => e.Identity).ToDictionary(g => g.Key, g => g.First());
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
            if (status.Name == null ? status.Status < 1 || status.Status >= 100 : !TypeMapper.Valid(status.Name) || status.Status < 100)
                context.ReportDiagnostic(Diagnostic.Create(Unsupported, null, status.Name, "use a general status or name a custom status starting at 100"));
        var candidate = string.Concat(enums.Select(e => e.Name + "\t" + e.Identity + "\t" + e.Signature + "\n").Concat(layouts.Select(x => x.Name + "\t" + x.Identity + "\t" + x.Signature + "\n"))
            .Concat(exports.OrderBy(e => e.Symbol, StringComparer.Ordinal).Select(e => e.Symbol + "\t" + e.Identity + "\t" + e.CSignature + "\n")));
        if (context.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)) return;
        var manifest = ManifestBuilder.Create(library, baseline, frozen ? exports.AsEnumerable() : exports.Concat(metadata), enums, layouts, mapper, handles, closedBy);
        if (frozen)
        {
            candidate = manifest.Text;
            if (Setting("NativeABIExpectedHash") is { Length: > 0 } hash && hash != manifest.NativeHash)
                throw new InvalidDataException("Unexpected native contract hash.");
        }
        if ((strict || frozen) && original != candidate)
            throw new InvalidDataException("Release requires the exact generated contract.");
        var header = HeaderWriter.Write(library, mapper, layouts, enums, exports);
        const string preamble = "// <auto-generated/>\n#nullable disable\n#pragma warning disable\nnamespace Rowles.NativeABI.Runtime;\n";
        var cs = new StringBuilder("internal static unsafe class NativeExports\n{\n");
        foreach (var e in exports.OrderBy(e => e.Symbol, StringComparer.Ordinal)) cs.Append(e.CsCode);
        context.Files["NativeExports"] = preamble + cs + "}\n";
        cs.Clear().Append("internal static class NativeEnums\n{\n" + string.Concat(enums.Select(e => e.Conversions())) + "}\n\n");
        context.Files["NativeEnums"] = preamble + cs;
        cs.Clear().Append("internal static partial class NativeHooks\n{\n    public static partial int Classify(global::System.Exception exception) => exception switch { " + string.Concat(classified.Select(x => TypeMapper.Cs(x.Type) + " => " + x.Status + ", ")) + "_ => 0 };\n");
        cs.Append("    public static partial string ClosedBy(object target) => target switch { " + string.Concat(closedBy.Select(x => TypeMapper.Cs(x.Type) + " => \"" + x.Function + "\", ")) + "_ => null };\n");
        var abi = frozen ? manifest.Abi : new Version(0, 1, 0);
        cs.Append("    internal static (int,int,int) AbiVersion => (" + abi.Major + "," + abi.Minor + "," + abi.Build +
            ");\n    internal const string ContractHash = " + SymbolDisplay.FormatLiteral(manifest.NativeHash, true) +
            ";\n    internal const string LibraryVersion = " + SymbolDisplay.FormatLiteral(Setting("Version"), true) + ";\n}\n");
        context.Files["NativeHooks"] = preamble + cs;
        cs.Clear().Append("internal static unsafe class NativeABIText\n{\n    /// <summary>Compares the layouts in the header with the ones .NET uses. Empty when they agree.</summary>\n    public static string VerifyLayouts()\n    {\n        var bad = \"\";\n" + string.Concat(layouts.Select(x => x.Verify())) + "        return bad;\n    }\n    public const string Header = ").Append(SymbolDisplay.FormatLiteral(header, true)).Append(";\n    public const string Baseline = ").Append(SymbolDisplay.FormatLiteral(lockTexts.FirstOrDefault() ?? "", true)).Append(";\n    public const string Lock = ")
          .Append(SymbolDisplay.FormatLiteral(candidate, true))
          .Append(";\n    public const string LibraryVersion = NativeHooks.LibraryVersion")
          .Append(";\n    public const string Manifest = ").Append(frozen ? "Lock" : SymbolDisplay.FormatLiteral(manifest.Text, true))
          .Append(";\n    public const string Skipped = ").Append(SymbolDisplay.FormatLiteral(skippedMembers.ToString(), true))
          .Append(";\n    public const string Report = ").Append(SymbolDisplay.FormatLiteral("written " + exports.Count(e => e.Origin == "written") + "\nprojected " + exports.Count(e => e.Origin == "projected") + " of " + considered + " members on " + projected.Count + " types\n"
            + string.Concat(skipped.OrderByDescending(s => s.Value).Select(s => "skipped " + s.Value + "\t" + s.Key + "\n")), true)).Append(";\n}\n");
        context.Files["NativeABIText"] = preamble + cs;
    }

    /// <summary>More for a derived type than for its base types and interfaces.</summary>
    private static int Depth(INamedTypeSymbol type)
    {
        int depth = type.AllInterfaces.Length;
        for (var t = type; t != null; t = t.BaseType) depth++;
        return depth;
    }

    private static void Count(IDictionary<string, int> d, string key) { d.TryGetValue(key, out var n); d[key] = n + 1; }
    /// <summary>C# can call a static member of an interface that types implement only through a type parameter.</summary>
    private static bool IsStaticVirtual(ISymbol member) => member.IsStatic && (member.IsAbstract || member.IsVirtual);

    /// <summary>Whether the type can be a type argument, which every handle needs.</summary>
    private static bool CanBeArgument(INamedTypeSymbol type) => type.TypeKind != TypeKind.Interface ||
        !type.AllInterfaces.Add(type).Any(i => i.GetMembers().Any(m => m.IsStatic && m.IsAbstract));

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
                if (m.DeclaredAccessibility != Accessibility.Public || IsObsolete(m) || IsStaticVirtual(m)) continue;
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

    private static IEnumerable<(IMethodSymbol, string)> Accessors(ISymbol member)
    {
        if (member is IMethodSymbol m) { yield return (m, m.GetDocumentationCommentId()); yield break; }
        var p = (IPropertySymbol)member;
        if (p.GetMethod?.DeclaredAccessibility == Accessibility.Public) yield return (p.GetMethod, p.GetMethod.GetDocumentationCommentId());
        if (p.SetMethod is { IsInitOnly: false } && p.SetMethod.DeclaredAccessibility == Accessibility.Public && !p.IsStatic && p.ContainingType.IsReferenceType) yield return (p.SetMethod, p.SetMethod.GetDocumentationCommentId());
    }

}
