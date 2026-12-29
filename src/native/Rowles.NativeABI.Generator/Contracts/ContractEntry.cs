using System;
using System.Linq;

namespace Rowles.NativeABI.Contracts;

internal sealed class ContractEntry
{
    internal ContractEntry(string symbol, string identity, string signature, string kind, string target, params string[] dependencies)
    {
        Symbol = symbol;
        Identity = identity;
        Signature = signature;
        Kind = kind;
        Target = target;
        Dependencies = dependencies.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    internal string Symbol { get; }
    internal string Identity { get; }
    internal string Signature { get; }
    internal string Kind { get; }
    internal string Target { get; }
    internal string[] Dependencies { get; }
    internal string Legacy => Symbol + "\t" + Identity + "\t" + Signature + "\n";
    internal string Native => Symbol + "\t" + Signature + "\t" + string.Join(",", Dependencies) + "\n";
    internal string Binding => Symbol + "\t" + Identity + "\t" + Kind + "\t" + Target + "\n";
    internal string Row => Legacy.TrimEnd('\n') + "\t" + Kind + "\t" + Target + "\t" +
        (Dependencies.Length == 0 ? "-" : string.Join(",", Dependencies)) + "\n";
}
