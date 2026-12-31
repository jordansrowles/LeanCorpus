using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Rowles.NativeABI.Contracts;

namespace Rowles.NativeABI.Generator;

internal sealed class FrozenSelection
{
    private readonly Manifest _manifest;
    private readonly Dictionary<string, ContractEntry> _projections;
    private readonly HashSet<string> _types;
    private readonly ILookup<string, ContractEntry> _handles;

    internal FrozenSelection(Manifest manifest)
    {
        _manifest = manifest;
        _projections = manifest.Entries.Values.Where(e => e.Kind == "projection").ToDictionary(e => e.Identity, StringComparer.Ordinal);
        _types = new HashSet<string>(_projections.Keys.Select(k => k.Split('|')[0]), StringComparer.Ordinal);
        _handles = manifest.Entries.Values.Where(e => e.Kind == "handle").ToLookup(e => e.Target, StringComparer.Ordinal);
    }

    internal bool Projects(INamedTypeSymbol type) => _types.Contains(TypeMapper.Cs(type));
    internal string Handle(INamedTypeSymbol type) => _handles[ManifestBuilder.Target(type)].FirstOrDefault()?.Symbol;
    internal bool Includes(INamedTypeSymbol type) => Projects(type) || Handle(type) != null;
    internal bool Approves(string identity) => _projections.ContainsKey(identity);

    internal bool Approves(string identity, IMethodSymbol method)
    {
        if (!_projections.TryGetValue(identity, out var binding)) return false;
        CheckTarget(binding, method);
        return true;
    }

    internal bool Includes(string symbol, IMethodSymbol method)
    {
        var kind = ManifestBuilder.Kind(method);
        if (_manifest.Entries.TryGetValue(symbol, out var binding) && binding.Kind == kind)
        {
            CheckTarget(binding, method);
            return true;
        }
        var handle = Manifest.RuntimeHandle(_manifest.Prefix, symbol);
        if (kind == "runtime" && (handle.Length == 0 || _manifest.Entries.ContainsKey(handle)))
            throw new InvalidDataException("Missing runtime export " + symbol);
        return false;
    }

    private static void CheckTarget(ContractEntry binding, IMethodSymbol method)
    {
        if (binding.Target != ManifestBuilder.Target(method))
            throw new InvalidDataException("Managed binding differs for " + binding.Symbol);
    }
}
