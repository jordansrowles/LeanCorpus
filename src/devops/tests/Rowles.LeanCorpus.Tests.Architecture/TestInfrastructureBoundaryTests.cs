using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

public sealed class TestInfrastructureBoundaryTests
{
    [Theory]
    [InlineData("Chaos")]
    [InlineData("CodecKit")]
    public void SharedInfrastructureUsesOnlyItsOwnContracts(string component)
    {
        string root = RepositoryPaths.FromRoot("src", "devops", "tests", "Rowles.LeanCorpus.Tests.Shared", component);
        var failures = new List<string>();
        string[] files = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (string path in files)
        {
            foreach (string name in ForbiddenReferences(File.ReadAllText(path), component))
                failures.Add($"{Path.GetFileName(path)} references {name}");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Theory]
    [InlineData("using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;", false)]
    [InlineData("using Rowles.LeanCorpus.Tests.Shared.ChaosOther;", true)]
    [InlineData("using Store = global::Rowles.LeanCorpus.Store;", true)]
    [InlineData("class Sample { Xunit.FactAttribute Field; }", true)]
    [InlineData("class Sample { Xunitish.FactAttribute Field; }", false)]
    [InlineData("using Xunit;", true)]
    public void ChaosBoundaryChecksCompleteNames(string source, bool forbidden) =>
        Assert.Equal(forbidden, ForbiddenReferences(source).Any());

    private static IEnumerable<string> ForbiddenReferences(string source, string component = "Chaos")
    {
        string allowed = "Rowles.LeanCorpus.Tests.Shared." + component;
        string[] forbidden = ["Rowles.LeanCorpus", "Xunit", "FsCheck", "Microsoft.Testing"];
        var token = TestContext.Current.CancellationToken;
        var root = CSharpSyntaxTree.ParseText(source, cancellationToken: token).GetRoot(token);
        var names = root.DescendantNodes().OfType<UsingDirectiveSyntax>().Select(item => item.NamespaceOrType.ToString())
            .Concat(root.DescendantNodes().OfType<QualifiedNameSyntax>()
                // Roslyn exposes each prefix as another node. Only the outer name identifies the dependency.
                .Where(item => item.Parent is not QualifiedNameSyntax &&
                    !item.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any(ns => ns.Name.Span.Contains(item.Span)))
                .Select(item => item.ToString()));
        foreach (string raw in names.Distinct(StringComparer.Ordinal))
        {
            string name = raw.StartsWith("global::", StringComparison.Ordinal) ? raw[8..] : raw;
            if (name == allowed || name.StartsWith(allowed + ".", StringComparison.Ordinal))
                continue;
            if (component == "CodecKit" && (name == "Rowles.LeanCorpus.Codecs.CodecKit" ||
                name.StartsWith("Rowles.LeanCorpus.Codecs.CodecKit.", StringComparison.Ordinal)))
                continue;
            if (forbidden.Any(prefix => name == prefix || name.StartsWith(prefix + ".", StringComparison.Ordinal)))
                yield return name;
        }
    }

    [Theory]
    [InlineData("Shared", "Chaos", "Shared.Chaos")]
    [InlineData("Shared", "CodecKit", "Shared.CodecKit")]
    [InlineData("Core", "Foundation/Chaos/Storage", "Core.Infrastructure.Chaos.Storage")]
    [InlineData("Core", "Foundation/Chaos/Indexing", "Core.Infrastructure.Chaos.Indexing")]
    [InlineData("Core", "Foundation/Chaos/Recovery", "Core.Infrastructure.Chaos.Recovery")]
    [InlineData("Core", "Foundation/Chaos/Evidence", "Core.Infrastructure.Chaos.Evidence")]
    [InlineData("Core", "Foundation/Chaos/Fixtures", "Core.Infrastructure.Chaos.Fixtures")]
    [InlineData("Core", "Foundation/Chaos/StateMachine", "Core.Infrastructure.Chaos.StateMachine")]
    [InlineData("Core", "Index/Chaos/StateMachine", "Core.Index.Chaos.StateMachine")]
    public void InfrastructureContractsHaveTheirOwnFileAndNamespace(string project, string folder, string prefix)
    {
        string root = RepositoryPaths.FromRoot("src", "devops", "tests", "Rowles.LeanCorpus.Tests." + project, folder);
        var paths = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(paths);
        foreach (string path in paths)
        {
            var token = TestContext.Current.CancellationToken;
            var unit = CSharpSyntaxTree.ParseText(File.ReadAllText(path), cancellationToken: token).GetCompilationUnitRoot(token);
            var ns = Assert.Single(unit.Members.OfType<BaseNamespaceDeclarationSyntax>());
            string suffix = Path.GetDirectoryName(Path.GetRelativePath(root, path))!.Replace(Path.DirectorySeparatorChar, '.');
            string expected = "Rowles.LeanCorpus.Tests." + prefix + (suffix.Length == 0 ? "" : "." + suffix);
            Assert.Equal(expected, ns.Name.ToString());
            var declaration = Assert.IsAssignableFrom<BaseTypeDeclarationSyntax>(Assert.Single(ns.Members));
            Assert.Equal(Path.GetFileNameWithoutExtension(path), declaration.Identifier.Text);
            Assert.DoesNotContain(declaration.DescendantNodes().OfType<BaseTypeDeclarationSyntax>(),
                type => type.Modifiers.Any(SyntaxKind.InternalKeyword) || type.Modifiers.Any(SyntaxKind.PublicKeyword));
        }
    }

    [Fact]
    public void EveryChaosInfrastructureFolderIsChecked()
    {
        var folders = Directory.GetDirectories(RepositoryPaths.FromRoot("src", "devops", "tests", "Rowles.LeanCorpus.Tests.Core", "Foundation", "Chaos"))
            .Select(static path => "Foundation/Chaos/" + Path.GetFileName(path)).Order(StringComparer.Ordinal);
        var tested = typeof(TestInfrastructureBoundaryTests).GetMethod(nameof(InfrastructureContractsHaveTheirOwnFileAndNamespace))!
            .GetCustomAttributes(typeof(InlineDataAttribute), inherit: false).Cast<InlineDataAttribute>()
            .Select(static attribute => (string)attribute.Data[1]!).Where(static folder => folder.StartsWith("Foundation/Chaos/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        Assert.Equal(folders, tested);
    }
}
