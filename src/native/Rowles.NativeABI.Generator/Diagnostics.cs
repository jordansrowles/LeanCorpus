using Microsoft.CodeAnalysis;

namespace Rowles.NativeABI.Generator;

internal static class Diagnostics
{
    private static DiagnosticDescriptor Rule(string id, string text, DiagnosticSeverity severity) => new DiagnosticDescriptor(id, text, text, "NativeABI", severity, true);
    internal static readonly DiagnosticDescriptor Unsupported = Rule("NABI001", "'{0}' cannot be exported: {1}", DiagnosticSeverity.Error);
    internal static readonly DiagnosticDescriptor NotBlittable = Rule("NABI002", "Struct '{0}' cannot cross the C boundary: field '{1}' has no fixed C layout", DiagnosticSeverity.Error);
    internal static readonly DiagnosticDescriptor Removed = Rule("NABI003", "ABI break: '{0}' ({1}) is in the lock file but is no longer exported", DiagnosticSeverity.Error);
    internal static readonly DiagnosticDescriptor Changed = Rule("NABI004", "ABI break: '{0}' was '{1}' and is now '{2}'", DiagnosticSeverity.Error);
    internal static readonly DiagnosticDescriptor Added = Rule("NABI005", "{0} new exports are not in the lock file, for example '{1}'", DiagnosticSeverity.Warning);
    internal static readonly DiagnosticDescriptor BadStruct = Rule("NABI007", "Struct '{0}' cannot be extended safely: {1}", DiagnosticSeverity.Error);
    internal static readonly DiagnosticDescriptor TypeBroken = Rule("NABI008", "ABI break: '{0}': {1}", DiagnosticSeverity.Error);
    internal static readonly DiagnosticDescriptor TypeGrew = Rule("NABI009", "'{0}' gained {1}; programs built earlier do not know it", DiagnosticSeverity.Warning);
    internal static readonly DiagnosticDescriptor Renumbered = Rule("NABI010", "'{0}' was renumbered in C#; its C values stay as locked", DiagnosticSeverity.Warning);
    internal static readonly DiagnosticDescriptor NoLibrary = Rule("NABI011", "Add [assembly: NativeLibrary(\"prefix\")]", DiagnosticSeverity.Error);
    internal static readonly DiagnosticDescriptor Duplicate = Rule("NABI006", "Two members would export the C symbol '{0}'", DiagnosticSeverity.Error);
}
