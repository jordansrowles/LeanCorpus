using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Rowles.NativeABI.Contracts;
using Rowles.NativeABI.Generator.Model;

namespace Rowles.NativeABI.Generator;

internal static class ManifestBuilder
{
    internal static string Target(ISymbol symbol) =>
        symbol.ContainingAssembly.Identity.Name + ":" + symbol.GetDocumentationCommentId() + "|" +
        symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) +
        (symbol is IMethodSymbol method ? (method.IsStatic ? " static " : " instance ") + TypeMapper.Cs(method.ReturnType) : "");

    internal static string Kind(IMethodSymbol method) =>
        method.ContainingType.ToDisplayString() == "Rowles.NativeABI.Runtime.NativeCommon" ? "runtime" : "adapter";

    internal static Manifest Create(string library, Manifest baseline, IEnumerable<Export> exports,
        IEnumerable<EnumContract> enums, IEnumerable<StructContract> layouts, TypeMapper mapper,
        Dictionary<ITypeSymbol, string> handles, List<(INamedTypeSymbol Type, string Function)> closedBy)
    {
        var rows = new List<ContractEntry>();
        foreach (var item in enums)
            rows.Add(new ContractEntry(item.Name, item.Identity, item.Signature, "enum", Target(item.Type)));
        foreach (var item in layouts)
            rows.Add(new ContractEntry(item.Name, item.Identity, item.Signature, "struct", Target(item.Type)));
        var support = exports.Where(e => e.Kind == "runtime").ToLookup(e => Manifest.RuntimeHandle(library, e.Symbol), StringComparer.Ordinal);
        foreach (var name in mapper.UsedHandles)
        {
            var type = handles.FirstOrDefault(pair => pair.Value == name).Key;
            var release = closedBy.FirstOrDefault(pair => IsOrInherits(type, pair.Type)).Function ?? library + "_free";
            var dependencies = support[name].Select(e => e.Symbol).Concat(new[] { release });
            rows.Add(new ContractEntry(name, "H:" + name, "handle", "handle", type == null ? name : Target(type), dependencies.ToArray()));
        }
        foreach (var export in exports)
        {
            var signature = export.CSignature;
            if (export.Symbol == library + "_free") signature = signature.Split(new[] { " | close " }, StringSplitOptions.None)[0];
            var dependencies = new List<string>(export.Dependencies) { library + "_error" };
            if (export.Symbol == library + "_error_status") dependencies.Add(library + "_status");
            rows.Add(new ContractEntry(export.Symbol, export.Identity, signature, export.Kind, export.Target, dependencies.ToArray()));
        }
        return new Manifest(library, baseline?.Abi.ToString() ?? "0.1.0", rows);
    }

    /// <summary>The generated ClosedBy switch matches in this way, and takes the first rule that fits.</summary>
    private static bool IsOrInherits(ITypeSymbol type, ITypeSymbol closed)
    {
        for (var t = type; t != null; t = t.BaseType)
            if (SymbolEqualityComparer.Default.Equals(t, closed)) return true;
        return type != null && type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, closed));
    }
}
