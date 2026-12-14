using System.IO.MemoryMappedFiles;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

/// <summary>
/// Every Core filesystem mutation goes through the Store funnel, so chaos plans observe it and
/// production retries stay in one place. Exemptions are listed with their reason and must stay in use.
/// </summary>
public sealed class StorageFunnelTests
{
    private sealed record Exemption(string File, string? Member, string? Type, string? Method, string Reason);

    private static readonly Exemption[] Exemptions =
    [
        new("Store/FileOpenRetry.cs", null, null, null, "The funnel itself."),
        new("Store/MMapDirectory.cs", null, "System.IO.Directory", "CreateDirectory", "Directory bootstrap precedes the writer and any observer."),
        // The 5.0 probe creates the root before an owner exists and reacquires the exclusive lock
        // to undo a failed open. Preserve its fail-fast semantics.
        new("Store/IndexDirectoryProbe.cs", "Create", "System.IO.Directory", "CreateDirectory", "The probe creates the root before any owner exists."),
        new("Store/IndexDirectoryProbe.cs", "DeleteOwned", "System.IO.FileStream", ".ctor", "The probe reacquires its exclusive lock without retry to undo a failed open."),
        new("Store/IndexDirectoryProbe.cs", "DeleteOwned", "System.IO.File", "Delete", "The probe deletes its own lock file while holding it."),
        new("Store/IndexDirectoryProbe.cs", "DeleteIfEmpty", "System.IO.Directory", "Delete", "The probe removes a root it created and left empty."),
    ];

    private static readonly string[] FileSystemTypes =
    [
        "System.IO.File", "System.IO.Directory", "System.IO.FileStream", "System.IO.FileInfo", "System.IO.DirectoryInfo",
        "System.IO.FileSystemInfo", "System.IO.RandomAccess", "System.IO.MemoryMappedFiles.MemoryMappedFile"
    ];

    [Fact]
    public void CoreFileMutationsUseTheStoreFunnel()
    {
        string root = RepositoryPaths.FromRoot("src", "core", "Rowles.LeanCorpus");
        var sources = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(path => (Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllText(path)));
        var used = new HashSet<Exemption>();
        var failures = Scan(sources, Exemptions, used);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        var stale = Exemptions.Where(exemption => !used.Contains(exemption)).Select(exemption => exemption.ToString()).ToArray();
        Assert.True(stale.Length == 0, "Unused funnel exemptions: " + string.Join(Environment.NewLine, stale));
    }

    /// <summary>Each line below bypasses the funnel; the guard must report every one and nothing else.</summary>
    [Fact]
    public void GuardReportsEachKindOfBypass()
    {
        const string source = """
            using System.IO;
            using System.IO.MemoryMappedFiles;
            class Bypass
            {
                void Run(string path, Microsoft.Win32.SafeHandles.SafeFileHandle handle, FileInfo info, FileMode mode)
                {
                    File.Open(path, FileMode.Open);
                    File.Open(path, FileMode.Create, FileAccess.Read);
                    File.Open(path, mode, FileAccess.Read);
                    File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write);
                    info.Open(FileMode.Truncate, FileAccess.ReadWrite);
                    RandomAccess.Write(handle, new byte[1], 0);
                    RandomAccess.SetLength(handle, 0);
                    MemoryMappedFile.CreateFromFile(path);
                    File.SetLastWriteTimeUtc(path, default);
                    File.SetUnixFileMode(path, UnixFileMode.UserRead);
                    info.LastWriteTimeUtc = default;
                    info.Attributes = FileAttributes.Normal;
                    new FileStream(path, FileMode.Open);
                    File.WriteAllBytes(path, []);
                    File.Delete(path);
                    File.Open(path, FileMode.Open, FileAccess.Read);
                    File.OpenHandle(path, FileMode.Open);
                    File.ReadAllBytes(path);
                    _ = info.Length;
                }
            }
            """;
        var failures = Scan([("Bypass.cs", source)], [], []);
        // Lines 7 to 21 bypass the funnel; lines 22 to 25 only read.
        Assert.Equal(Enumerable.Range(7, 15).Select(line => $"line {line} "),
            failures.Select(failure => failure[failure.IndexOf("line ", StringComparison.Ordinal)..(failure.IndexOf(" uses", StringComparison.Ordinal) + 1)]));
    }

    [Fact]
    public void ChaosCommonStaysIndependentOfTheEngineAndTestFrameworks()
    {
        string root = RepositoryPaths.FromRoot("src", "devops", "tests", "Rowles.LeanCorpus.Tests.Shared", "Chaos");
        var failures = new List<string>();
        foreach (string path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            foreach (string name in ForbiddenReferences(File.ReadAllText(path)))
                failures.Add($"{Path.GetFileName(path)} references {name}");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Theory]
    [InlineData("using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;", false)]
    [InlineData("using Rowles.LeanCorpus.Tests.Shared.ChaosOther;", true)]
    [InlineData("using Store = global::Rowles.LeanCorpus.Store;", true)]
    [InlineData("class Sample { Xunit.FactAttribute Field; }", true)]
    public void ChaosBoundaryChecksCompleteNames(string source, bool forbidden) =>
        Assert.Equal(forbidden, ForbiddenReferences(source).Any());

    private static IEnumerable<string> ForbiddenReferences(string source)
    {
        const string allowed = "Rowles.LeanCorpus.Tests.Shared.Chaos";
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
            if (project == "Shared")
            {
                Assert.DoesNotContain(unit.Usings, directive =>
                    directive.NamespaceOrType.ToString().StartsWith("Rowles.LeanCorpus.Tests.Core", StringComparison.Ordinal));
            }
        }
    }

    private static List<string> Scan(IEnumerable<(string Path, string Text)> sources, Exemption[] exemptions, HashSet<Exemption> used)
    {
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var trees = sources.Select(source => CSharpSyntaxTree.ParseText(source.Text, options, source.Path)).ToArray();
        var globals = CSharpSyntaxTree.ParseText("global using System.IO;", options);
        var compilation = CSharpCompilation.Create("StorageFunnel", [.. trees, globals],
        [
            MetadataReference.CreateFromFile(typeof(File).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(MemoryMappedFile).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Microsoft.Win32.SafeHandles.SafeFileHandle).Assembly.Location)
        ]);
        var failures = new List<string>();
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                ISymbol? symbol = node switch
                {
                    InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax => model.GetSymbolInfo(node).Symbol,
                    // Property setters, such as FileInfo.LastWriteTimeUtc or Attributes.
                    AssignmentExpressionSyntax assignment => model.GetSymbolInfo(assignment.Left).Symbol,
                    _ => null
                };
                if (symbol?.ContainingType?.ToDisplayString() is not { } type || !FileSystemTypes.Contains(type))
                    continue;
                if (!Mutates(symbol, node, model))
                    continue;
                string name = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ? ".ctor" : symbol.Name;
                string? member = node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
                var exemption = exemptions.FirstOrDefault(item => item.File == tree.FilePath &&
                    (item.Member is null || item.Member == member) && (item.Type is null || item.Type == type) &&
                    (item.Method is null || item.Method == name));
                if (exemption is not null)
                {
                    used.Add(exemption);
                    continue;
                }
                failures.Add($"{tree.FilePath} line {node.GetLocation().GetLineSpan().StartLinePosition.Line + 1} uses {type}.{name}");
            }
        }
        return failures;
    }

    private static bool Mutates(ISymbol symbol, SyntaxNode node, SemanticModel model)
    {
        if (symbol is IPropertySymbol)
            return node is AssignmentExpressionSyntax;
        if (symbol is not IMethodSymbol method)
            return false;
        string type = method.ContainingType.ToDisplayString();
        if (type == "System.IO.FileStream" && method.MethodKind == MethodKind.Constructor)
            return true;
        if (type == "System.IO.RandomAccess")
            return method.Name is "Write" or "WriteAsync" or "SetLength";
        if (type == "System.IO.MemoryMappedFiles.MemoryMappedFile")
            return method.Name is "CreateFromFile" or "CreateNew" or "CreateOrOpen" &&
                method.Parameters.FirstOrDefault()?.Type.SpecialType == SpecialType.System_String;
        if (method.Name is "Open" or "OpenHandle")
            return !ReadOnlyOpen(method, node, model);
        return method.Name is "Move" or "MoveTo" or "Delete" or "Copy" or "CopyTo" or "Replace" or "Create" or
            "CreateDirectory" or "CreateText" or "OpenWrite" or "SetAttributes" or "CreateSymbolicLink" or
            "Encrypt" or "Decrypt" or "SetUnixFileMode" or "SetLength" ||
            method.Name.StartsWith("WriteAll", StringComparison.Ordinal) ||
            method.Name.StartsWith("Append", StringComparison.Ordinal) ||
            method.Name.StartsWith("SetCreationTime", StringComparison.Ordinal) ||
            method.Name.StartsWith("SetLastWriteTime", StringComparison.Ordinal) ||
            method.Name.StartsWith("SetLastAccessTime", StringComparison.Ordinal);
    }

    // An open is read-only only when its mode is a constant Open and its access a constant Read.
    // Without an access argument File.Open grants ReadWrite and OpenHandle grants Read.
    private static bool ReadOnlyOpen(IMethodSymbol method, SyntaxNode node, SemanticModel model)
    {
        if (node is not InvocationExpressionSyntax invocation)
            return false;
        object? Argument(string parameter)
        {
            int index = method.Parameters.IndexOf(method.Parameters.FirstOrDefault(item => item.Name == parameter)!);
            if (index < 0)
                return null;
            var argument = invocation.ArgumentList.Arguments.FirstOrDefault(item => item.NameColon?.Name.Identifier.ValueText == parameter)
                ?? (index < invocation.ArgumentList.Arguments.Count && invocation.ArgumentList.Arguments[index].NameColon is null
                    ? invocation.ArgumentList.Arguments[index] : null);
            return argument is null ? "default" : model.GetConstantValue(argument.Expression) is { HasValue: true } value ? value.Value : "unknown";
        }
        object? mode = Argument("mode");
        object? access = Argument("access");
        bool openMode = mode is int value ? value == (int)FileMode.Open : mode is "default" && method.Name == "OpenHandle";
        bool readAccess = access is int granted ? granted == (int)FileAccess.Read : access is "default" && method.Name == "OpenHandle";
        return openMode && readAccess;
    }
}
