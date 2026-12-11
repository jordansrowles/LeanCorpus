using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Rowles.LeanCorpus.Analyzers;

/// <summary>Enforces repository-owned removal deadlines at compilation time.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RemoveInAnalyser : DiagnosticAnalyzer
{
    private const string AttributeName = "Rowles.LeanCorpus.Annotations.RemoveInAttribute";
    private const string Category = "LeanCorpus.Deprecation";

    private static readonly DiagnosticDescriptor DeadlineReached = new(
        "LCDEP001", "Removal deadline reached",
        "'{0}' must be removed: its removal version is {1} and the project version is {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidDeadline = new(
        "LCDEP002", "Invalid removal version",
        "'{0}' has invalid removal version '{1}'; use one to three non-negative numeric components",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnresolvedVersion = new(
        "LCDEP003", "Project version is unavailable",
        "Cannot enforce RemoveIn deadlines: MSBuild Version '{0}' is missing or invalid",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        customTags: new[] { WellKnownDiagnosticTags.CompilationEnd });

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(DeadlineReached, InvalidDeadline, UnresolvedVersion);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            INamedTypeSymbol? attributeType = start.Compilation.GetTypeByMetadataName(AttributeName);
            if (attributeType is null ||
                !SymbolEqualityComparer.Default.Equals(attributeType.ContainingAssembly, start.Compilation.Assembly))
                return;

            start.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.Version", out string? rawVersion);
            string numericVersion = rawVersion ?? string.Empty;
            int suffix = numericVersion.IndexOfAny(new[] { '-', '+' });
            if (suffix >= 0)
                numericVersion = numericVersion.Substring(0, suffix);
            bool hasVersion = TryParseVersion(numericVersion, out Version projectVersion);
            int hasAnnotations = 0;

            start.RegisterSymbolAction(symbolContext =>
            {
                // Roslyn exposes merged attributes on both partial member symbols.
                // Analyse the definition once, including annotations on the implementation.
                if (symbolContext.Symbol is IMethodSymbol { PartialDefinitionPart: not null } or
                    IPropertySymbol { PartialDefinitionPart: not null } or
                    IEventSymbol { PartialDefinitionPart: not null })
                    return;

                foreach (AttributeData attribute in symbolContext.Symbol.GetAttributes())
                {
                    if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType))
                        continue;

                    Interlocked.Exchange(ref hasAnnotations, 1);
                    string? deadline = attribute.ConstructorArguments.Length == 1
                        ? attribute.ConstructorArguments[0].Value as string : null;
                    Location location = attribute.ApplicationSyntaxReference?.GetSyntax(symbolContext.CancellationToken).GetLocation()
                        ?? symbolContext.Symbol.Locations[0];
                    string name = symbolContext.Symbol.ToDisplayString();
                    if (!TryParseVersion(deadline, out Version removalVersion))
                        symbolContext.ReportDiagnostic(Diagnostic.Create(InvalidDeadline, location, name, deadline ?? "<null>"));
                    else if (hasVersion && projectVersion.CompareTo(removalVersion) >= 0)
                        symbolContext.ReportDiagnostic(Diagnostic.Create(DeadlineReached, location, name, removalVersion, rawVersion));
                }
            }, SymbolKind.NamedType, SymbolKind.Method, SymbolKind.Property, SymbolKind.Field, SymbolKind.Event);

            start.RegisterCompilationEndAction(end =>
            {
                if (!hasVersion && Volatile.Read(ref hasAnnotations) != 0)
                    end.ReportDiagnostic(Diagnostic.Create(UnresolvedVersion, Location.None, rawVersion ?? "<missing>"));
            });
        });
    }

    private static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrEmpty(text))
            return false;
        string[] parts = text!.Split('.');
        if (parts.Length > 3)
            return false;
        int[] components = new int[3];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out components[i]))
                return false;
        }
        version = new Version(components[0], components[1], components[2]);
        return true;
    }
}
