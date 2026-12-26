using System.Reflection.Emit;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

public sealed class AotBoundaryTests
{
    internal static readonly Type[] ForbiddenTypes =
    [
        typeof(DynamicMethod),
        typeof(ILGenerator),
        typeof(AssemblyBuilder),
        typeof(ModuleBuilder),
        typeof(TypeBuilder),
        typeof(MethodBuilder),
        typeof(ConstructorBuilder),
        typeof(FieldBuilder),
        typeof(PropertyBuilder),
        typeof(EventBuilder),
    ];

    [Fact]
    public void Production_code_must_not_depend_on_runtime_IL_generation()
    {
        var failures = DependencyInspector.FindViolations(
            ArchitectureContext.CoreAssembly,
            static _ => true,
            dependency => ForbiddenTypes.Any(forbidden => DependencyInspector.IsExactType(dependency, forbidden)));

        RuleAssert.Empty("Production types must not depend on runtime IL-generation types:", failures);
    }

    [Fact]
    public void Expressions_must_be_interpreted_and_not_compiled()
    {
        const string call = ".Compile(";
        string linq = RepositoryPaths.FromRoot("src", "core", "Rowles.LeanCorpus", "Linq");
        var calls = Directory.EnumerateFiles(linq, "*.cs", SearchOption.AllDirectories)
            .SelectMany(static file => File.ReadLines(file).Select(line => (File: Path.GetFileName(file), Line: line.Trim())))
            .Where(static line => line.Line.Contains(call, StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(calls);
        RuleAssert.Empty("Compiling an expression generates code at run time, so ask for the interpreter:",
            calls.Where(static line => !line.Line.Contains(".Compile(preferInterpretation: true)", StringComparison.Ordinal))
                .Select(static line => $"{line.File}: {line.Line}"));
    }
}
