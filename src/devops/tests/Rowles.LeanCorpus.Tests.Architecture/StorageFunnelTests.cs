using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

public sealed class StorageFunnelTests
{
    [Fact]
    public void CoreFileMutationsUseTheStoreFunnel()
    {
        string root = RepositoryPaths.FromRoot("src", "core", "Rowles.LeanCorpus");
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var trees = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), options, Path.GetRelativePath(root, path).Replace('\\', '/')))
            .ToArray();
        var globals = CSharpSyntaxTree.ParseText("global using System.IO;", options);
        var compilation = CSharpCompilation.Create("StorageFunnel", [.. trees, globals],
            [MetadataReference.CreateFromFile(typeof(File).Assembly.Location)]);
        var failures = new List<string>();
        foreach (var tree in trees)
        {
            if (tree.FilePath is "Store/FileOpenRetry.cs" or "Store/PlatformFileSystem.cs")
                continue;
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes().OfType<ExpressionSyntax>())
            {
                if (node is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax))
                    continue;
                if (model.GetSymbolInfo(node).Symbol is not IMethodSymbol method)
                    continue;
                string type = method.ContainingType.ToDisplayString();
                if (type is not ("System.IO.File" or "System.IO.Directory" or "System.IO.FileStream" or "System.IO.FileInfo" or "System.IO.DirectoryInfo"))
                    continue;
                // Directory bootstrap precedes the writer. Existence checks and enumeration
                // in the lifetime registry are read-only. IndexInput owns mapping creation.
                if (tree.FilePath == "Store/MMapDirectory.cs" && method.Name == "CreateDirectory")
                    continue;
                // The 5.0 probe creates the root before an owner exists and reacquires
                // the exclusive lock to undo a failed open. Preserve its fail-fast semantics.
                if (tree.FilePath == "Store/IndexDirectoryProbe.cs")
                {
                    var member = node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
                    if ((member, type, method.Name) is ("Create", "System.IO.Directory", "CreateDirectory")
                        or ("DeleteOwned", "System.IO.FileStream", ".ctor")
                        or ("DeleteOwned", "System.IO.File", "Delete")
                        or ("DeleteIfEmpty", "System.IO.Directory", "Delete"))
                        continue;
                }
                if (method.Name is "Move" or "MoveTo" or "Delete" or "Copy" or "CopyTo" or "Replace" or "Create" or
                    "CreateDirectory" or "CreateText" or "OpenWrite" or "SetAttributes" or "CreateSymbolicLink" ||
                    method.Name.StartsWith("WriteAll", StringComparison.Ordinal) ||
                    method.Name.StartsWith("Append", StringComparison.Ordinal) ||
                    type == "System.IO.FileStream" && method.MethodKind == MethodKind.Constructor)
                    failures.Add($"{tree.FilePath} line {node.GetLocation().GetLineSpan().StartLinePosition.Line + 1} uses {method}");
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
