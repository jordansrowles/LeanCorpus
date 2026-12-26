using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

public sealed class StructuralConventionTests
{
    [Fact]
    public void Concrete_LeanDirectory_subclasses_must_be_sealed()
    {
        var failures = ArchitectureContext.CoreAssembly.GetTypes()
            .Where(type => type != typeof(LeanDirectory) && typeof(LeanDirectory).IsAssignableFrom(type))
            .Where(static type => !type.IsAbstract && !type.IsSealed)
            .Select(static type => type.FullName ?? type.Name);

        RuleAssert.Empty("Concrete LeanDirectory subclasses must be sealed:", failures);
    }

    [Fact]
    public void Exception_types_must_end_in_Exception()
    {
        var failures = ArchitectureContext.CoreAssembly.GetTypes()
            .Where(type => type != typeof(Exception) && typeof(Exception).IsAssignableFrom(type))
            .Where(static type => !type.Name.EndsWith("Exception", StringComparison.Ordinal))
            .Select(static type => type.FullName ?? type.Name);

        RuleAssert.Empty("Exception-derived types must end in 'Exception':", failures);
    }

    [Fact]
    public void Interface_names_must_begin_with_I()
    {
        var failures = ArchitectureContext.CoreAssembly.GetTypes()
            .Where(static type => type.IsInterface && !type.Name.StartsWith('I'))
            .Select(static type => type.FullName ?? type.Name);

        RuleAssert.Empty("Interfaces must begin with 'I':", failures);
    }

    [Fact]
    public void Parts_of_a_file_are_regions_and_not_lines_drawn_in_comments()
    {
        var drawn = new Regex(@"^\s*//\s*(?:[─═]{2,}|[-=*#_]{4,}|-{2,}\s+\S.*-{3,}\s*$)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        var failures = Directory.EnumerateFiles(RepositoryPaths.FromRoot("src"), "*.cs", SearchOption.AllDirectories)
            .Where(static file => !file.Split(Path.DirectorySeparatorChar).Any(static part => part is "bin" or "obj"))
            .SelectMany(file => File.ReadLines(file).Select((line, index) => (line, index))
                .Where(entry => drawn.IsMatch(entry.line))
                .Select(entry => $"{Path.GetRelativePath(RepositoryPaths.FromRoot("src"), file)}:{entry.index + 1}"));

        RuleAssert.Empty("Use #region in place of a line drawn in a comment:", failures);
    }

    [Fact]
    public void Core_global_usings_must_not_import_internal_namespaces()
    {
        string path = RepositoryPaths.FromRoot("src", "core", "Rowles.LeanCorpus", "GlobalUsings.cs");
        var failures = File.ReadLines(path)
            .Select(static line => line.Trim())
            .Where(static line => line.StartsWith("global using ", StringComparison.Ordinal)
                && line.TrimEnd(';').Split('.').Contains("Internal", StringComparer.Ordinal))
            .Select(line => $"{path}: {line}");

        RuleAssert.Empty("Core global usings must not import implementation namespaces:", failures);
    }
}
