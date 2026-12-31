using Microsoft.CodeAnalysis.Diagnostics;

namespace Rowles.NativeABI.Tests;

internal sealed class ManifestOptions(string? setting) : AnalyzerConfigOptions
{
    public override bool TryGetValue(string key, out string value)
    {
        value = key == "build_property." + setting ? "invalid" :
            key == "build_property.NativeABIMode" ? "Frozen" : "";
        return value.Length != 0;
    }
}
