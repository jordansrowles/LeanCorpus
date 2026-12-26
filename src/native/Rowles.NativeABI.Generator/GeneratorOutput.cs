using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Rowles.NativeABI.Generator;

internal sealed class GeneratorOutput
{
    public readonly Dictionary<string, string> Files = new Dictionary<string, string>();
    public readonly List<Diagnostic> Diagnostics = new List<Diagnostic>();
    public void ReportDiagnostic(Diagnostic diagnostic) => Diagnostics.Add(diagnostic);
}
