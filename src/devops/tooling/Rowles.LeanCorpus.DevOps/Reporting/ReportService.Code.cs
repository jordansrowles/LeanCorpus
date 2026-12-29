using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.FileSystemGlobbing;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Reporting;

internal sealed partial class ReportService
{
    private async Task<JsonObject> BuildCodeReportAsync(GitCommandContext git, string? pathPattern, int top, CancellationToken cancellationToken)
    {
        var source = await git.ReadTextAsync(["ls-files", "-z", "--", "*.cs"], cancellationToken).ConfigureAwait(false);
        var allCs = source.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(path => CreateMatcher(pathPattern) is not { } matcher || matcher.Match(path).HasMatches)
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        var production = allCs.Where(IsProductionFile).ToArray();
        var analysis = new List<CodeFileAnalysis>();
        foreach (var relativePath in allCs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.Combine(git.RepositoryRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath))
            {
                continue;
            }
            analysis.Add(await AnalyseCodeFileAsync(relativePath, fullPath, cancellationToken).ConfigureAwait(false));
        }
        var productionSet = production.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var productionAnalysis = analysis.Where(item => productionSet.Contains(item.Path)).ToArray();
        var dependencyGraph = await BuildDependencyGraphAsync(git, cancellationToken).ConfigureAwait(false);
        var untested = GetUntestedSource(allCs, top);
        var syntax = GetSyntaxFacts(analysis);
        var code = new
        {
            GodClasses = GetGodClasses(productionAnalysis, top),
            Dependencies = dependencyGraph,
            Untested = untested,
            Syntax = syntax,
            AotHygiene = new
            {
                AotFiles = productionAnalysis.Where(item => item.AotMatches.Length > 0).Select(item => new { item.Path, item.AotMatches }).ToArray(),
                BomFiles = analysis.Where(item => item.HasBom).Select(item => item.Path).ToArray(),
                CrlfFiles = analysis.Where(item => item.HasCrlf).Select(item => item.Path).ToArray(),
                TrailingWhitespaceFiles = analysis.Where(item => item.HasTrailingWhitespace).Select(item => item.Path).ToArray(),
                TabIndentFiles = analysis.Where(item => item.HasTabs).Select(item => item.Path).ToArray()
            }
        };
        return ToJsonObject(code);
    }

    private async Task<object?> BuildDependencyGraphAsync(GitCommandContext git, CancellationToken cancellationToken)
    {
        var solutionPath = RepositoryPaths.GetSolutionPath(git.RepositoryRoot);
        IReadOnlyList<string> projects;
        int? solutionProjectCount = null;
        int trackedProjectCount;
        bool? solutionGraphMatchesCli = null;
        string? solutionGraphNote = null;
        if (File.Exists(solutionPath))
        {
            var inspection = await new DotNetProjectInspector(git.ProcessRunner)
                .InspectSolutionAsync(git.Checkout, git.RunDirectory, cancellationToken).ConfigureAwait(false);
            if (inspection.Outcome != OutcomeKind.Success)
            {
                throw new InvalidOperationException(inspection.Failure ?? "Could not inspect the repository solution graph.");
            }
            var solutionProjects = inspection.Projects
                .Select(project => Path.GetRelativePath(git.RepositoryRoot, project.ProjectPath).Replace('\\', '/'))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            var trackedSource = await git.ReadTextAsync(["ls-files", "-z", "--", "*.csproj"], cancellationToken).ConfigureAwait(false);
            var trackedProjects = trackedSource.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            projects = solutionProjects.Concat(trackedProjects)
                .Distinct(pathComparer)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            solutionProjectCount = solutionProjects.Length;
            trackedProjectCount = trackedProjects.Length;
            solutionGraphMatchesCli = inspection.MatchesDotNetCli;
            solutionGraphNote = inspection.Failure;
        }
        else
        {
            var source = await git.ReadTextAsync(["ls-files", "-z", "--", "*.csproj"], cancellationToken).ConfigureAwait(false);
            projects = source.Split('\0', StringSplitOptions.RemoveEmptyEntries).OrderBy(path => path, StringComparer.Ordinal).ToArray();
            trackedProjectCount = projects.Count;
        }
        if (projects.Count == 0)
        {
            return null;
        }

        var resolver = new DotNetSdkResolver(git.ProcessRunner);
        var sdk = await resolver.ResolveAsync(git.Checkout, git.RunDirectory, cancellationToken).ConfigureAwait(false);
        if (sdk.Outcome != OutcomeKind.Success)
        {
            throw new InvalidOperationException(sdk.Failure ?? "Could not resolve the repository SDK for project graph evaluation.");
        }

        var metadata = new List<ProjectDependency>();
        var projectIndex = 0;
        foreach (var project in projects)
        {
            var projectPath = Path.Combine(git.RepositoryRoot, project.Replace('/', Path.DirectorySeparatorChar));
            var log = await git.RunTextAsync(["msbuild", projectPath, "-getItem:ProjectReference,PackageReference", "-property:Configuration=Release", "--disable-build-servers"], "dotnet", cancellationToken).ConfigureAwait(false);
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(log);
            }
            catch (JsonException exception)
            {
                throw new InvalidOperationException($"MSBuild returned invalid structured item data for '{project}': {exception.Message}", exception);
            }
            using (document)
            {
                var root = document.RootElement;
                var items = root.TryGetProperty("Items", out var itemElement) ? itemElement : root;
                var references = ReadItemIdentities(items, "ProjectReference");
                var packages = ReadItemIdentities(items, "PackageReference");
                var referencePaths = references
                    .Select(reference => ResolveProjectReference(git.RepositoryRoot, projectPath, reference))
                    .ToArray();
                metadata.Add(new ProjectDependency(project.Replace('\\', '/'), Path.GetFileNameWithoutExtension(project), referencePaths, packages.Length));
                projectIndex++;
                if (progress is not null && (projectIndex % 5 == 0 || projectIndex == projects.Count))
                {
                    progress($"Report project metadata: {projectIndex}/{projects.Count} projects evaluated.");
                }
            }
        }

        // Projects are keyed by repository-relative path: file names are not unique across the tree.
        var inbound = metadata.ToDictionary(project => project.Path, _ => 0, ProjectPathComparer);
        foreach (var project in metadata)
        {
            foreach (var reference in project.References)
            {
                if (inbound.ContainsKey(reference))
                {
                    inbound[reference]++;
                }
            }
        }
        var cycles = FindCycles(metadata);
        var ordered = metadata.OrderBy(project => project.Name, StringComparer.Ordinal)
            .ThenBy(project => project.Path, StringComparer.Ordinal)
            .Select(project => new
            {
                project.Name,
                project.Path,
                Refs = project.References.Select(Path.GetFileNameWithoutExtension).OrderBy(name => name, StringComparer.Ordinal).ToArray(),
                RefPaths = project.References.OrderBy(path => path, StringComparer.Ordinal).ToArray(),
                PackageCount = project.PackageCount,
                Inbound = inbound[project.Path]
            })
            .ToArray();
        return new
        {
            ProjectCount = metadata.Count,
            SolutionProjectCount = solutionProjectCount,
            TrackedProjectCount = trackedProjectCount,
            TotalPackageRefs = metadata.Sum(project => project.PackageCount),
            SolutionPersistenceMatchesDotNetCli = solutionGraphMatchesCli,
            SolutionGraphNote = solutionGraphNote,
            Projects = ordered,
            Cycles = cycles
        };
    }

    private static string[] ReadItemIdentities(JsonElement items, string name)
    {
        if (!items.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return array.EnumerateArray()
            .Where(item => item.TryGetProperty("Identity", out _))
            .Select(item => item.GetProperty("Identity").GetString() ?? string.Empty)
            .Where(value => value.Length > 0).ToArray();
    }

    private static string[] FindCycles(IReadOnlyList<ProjectDependency> projects)
    {
        var paths = projects.Select(project => project.Path).ToHashSet(ProjectPathComparer);
        var outgoing = projects.ToDictionary(
            project => project.Path,
            project => project.References.Where(paths.Contains).Distinct(ProjectPathComparer).ToArray(),
            ProjectPathComparer);
        var indegree = projects.ToDictionary(project => project.Path, _ => 0, ProjectPathComparer);
        foreach (var references in outgoing.Values)
        {
            foreach (var reference in references)
            {
                indegree[reference]++;
            }
        }
        var queue = new Queue<string>(indegree.Where(pair => pair.Value == 0).Select(pair => pair.Key).OrderBy(name => name, StringComparer.Ordinal));
        while (queue.TryDequeue(out var name))
        {
            foreach (var reference in outgoing[name])
            {
                if (--indegree[reference] == 0)
                {
                    queue.Enqueue(reference);
                }
            }
        }
        return indegree.Where(pair => pair.Value > 0).Select(pair => pair.Key).OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    private static object GetGodClasses(IReadOnlyList<CodeFileAnalysis> analysis, int top)
    {
        var basePaths = analysis.GroupBy(item => Path.GetFileNameWithoutExtension(item.Path), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Path, StringComparer.Ordinal);
        var groups = new Dictionary<string, List<CodeFileAnalysis>>(StringComparer.Ordinal);
        foreach (var item in analysis)
        {
            var baseName = Path.GetFileNameWithoutExtension(item.Path);
            var group = baseName;
            var dot = baseName.IndexOf('.');
            if (dot > 0 && basePaths.TryGetValue(baseName[..dot], out var basePath) &&
                string.Equals(Path.GetDirectoryName(basePath), Path.GetDirectoryName(item.Path), StringComparison.Ordinal))
            {
                group = baseName[..dot];
            }
            if (!groups.TryGetValue(group, out var files))
            {
                files = [];
                groups.Add(group, files);
            }
            files.Add(item);
        }
        var rows = groups.Select(pair =>
        {
            var lines = pair.Value.Sum(item => item.Lines);
            var severity = lines > 800 ? "severe" : lines > 400 ? "warn" : "ok";
            return new { Type = pair.Key, Lines = lines, Files = pair.Value.Select(item => item.Path).OrderBy(path => path, StringComparer.Ordinal).ToArray(), Severity = severity };
        }).OrderByDescending(item => item.Lines).ThenBy(item => item.Type, StringComparer.Ordinal).ToArray();
        return new
        {
            WarnThreshold = 400,
            SevereThreshold = 800,
            Flagged = rows.Where(item => item.Severity != "ok").ToArray(),
            SevereCount = rows.Count(item => item.Severity == "severe"),
            Top = rows.Take(top).ToArray()
        };
    }

    private static object GetUntestedSource(IReadOnlyList<string> files, int top)
    {
        var testStems = files.Where(IsTestOrBenchmarkFile).Select(Path.GetFileNameWithoutExtension)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var production = files.Where(path => (path.StartsWith("src/core/", StringComparison.Ordinal) || path.StartsWith("src/server/", StringComparison.Ordinal)) && !IsTestOrBenchmarkFile(path)).ToArray();
        var untested = production.Where(path =>
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var dot = name.IndexOf('.');
            var baseName = dot > 0 ? name[..dot] : name;
            return !testStems.Contains(name + "Tests") && !testStems.Contains(name + "Test") &&
                !testStems.Contains(baseName + "Tests") && !testStems.Contains(baseName + "Test");
        }).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        return new { ProductionCount = production.Length, TestFileCount = testStems.Count, UntestedCount = untested.Length, Untested = untested.Take(top).ToArray() };
    }

    private static object GetSyntaxFacts(IReadOnlyList<CodeFileAnalysis> analysis)
    {
        var types = analysis.SelectMany(item => item.Types).ToArray();
        var partialCount = types.Where(type => type.Partial)
            .Select(type => $"{type.Namespace}:{type.Kind}:{type.Name}")
            .Distinct(StringComparer.Ordinal)
            .Count();
        return new
        {
            FileCount = analysis.Count,
            TypeCount = types.Length,
            PartialTypeCount = partialCount,
            MethodCount = analysis.Sum(item => item.MethodCount),
            DynamicTypeCount = analysis.Sum(item => item.DynamicTypeCount),
            ReflectionPatternCount = analysis.Sum(item => item.AotMatches.Length),
            Types = types.OrderBy(type => type.Namespace, StringComparer.Ordinal).ThenBy(type => type.Name, StringComparer.Ordinal).ToArray()
        };
    }

    private static async Task<CodeFileAnalysis> AnalyseCodeFileAsync(string relativePath, string fullPath, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(bytes);
        var lines = text.Split('\n');
        var loc = lines.Count(line =>
        {
            var trimmed = line.Trim();
            return trimmed.Length > 0 && trimmed is not "{" and not "}" && !trimmed.StartsWith("//", StringComparison.Ordinal) &&
                !trimmed.StartsWith("/*", StringComparison.Ordinal) && !trimmed.StartsWith('*') && !trimmed.StartsWith("*/", StringComparison.Ordinal);
        });
        var tree = CSharpSyntaxTree.ParseText(text, cancellationToken: cancellationToken);
        var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
        var namespaceName = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? string.Empty;
        var types = root.DescendantNodes().Where(node => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
            .Select(node => node switch
            {
                BaseTypeDeclarationSyntax type => new SyntaxType(type.Identifier.ValueText, type.Kind().ToString(),
                    type.Parent is BaseNamespaceDeclarationSyntax namespaceSyntax ? namespaceSyntax.Name.ToString() : namespaceName,
                    type.Modifiers.Any(modifier => modifier.ValueText == "partial")),
                DelegateDeclarationSyntax @delegate => new SyntaxType(@delegate.Identifier.ValueText, "Delegate", namespaceName,
                    @delegate.Modifiers.Any(modifier => modifier.ValueText == "partial")),
                _ => throw new InvalidOperationException("Unexpected type declaration node.")
            }).ToArray();
        var methods = root.DescendantNodes().Count(node => node is MethodDeclarationSyntax or ConstructorDeclarationSyntax or LocalFunctionStatementSyntax);
        var dynamicCount = root.DescendantNodes().OfType<PredefinedTypeSyntax>().Count(node => node.Keyword.ValueText == "dynamic");
        var aotMatches = AotHostilePattern.Matches(text).Select(match => match.Value).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        return new CodeFileAnalysis(
            relativePath,
            loc,
            hasBom,
            text.Contains("\r\n", StringComparison.Ordinal),
            Regex.IsMatch(text, @"(?m)[ \t]+$", RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout),
            Regex.IsMatch(text, @"(?m)^\t", RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout),
            aotMatches,
            types,
            methods,
            dynamicCount);
    }

    private static object GetIllegalNames(IReadOnlyList<TrackedFile> tree)
    {
        var reservedChars = new List<string>();
        var deviceNames = new List<string>();
        var trailing = new List<string>();
        var control = new List<string>();
        var lowerIndex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CON", "PRN", "AUX", "NUL" };
        for (var index = 0; index <= 9; index++)
        {
            devices.Add($"COM{index}");
            devices.Add($"LPT{index}");
        }
        foreach (var item in tree)
        {
            var name = Path.GetFileName(item.Path);
            if (Regex.IsMatch(name, @"[<>:""\\|?*]", RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout)) reservedChars.Add(item.Path);
            if (Regex.IsMatch(name, @"[\x00-\x1f]", RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout)) control.Add(item.Path);
            if (Regex.IsMatch(name, @"[. ]$", RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout)) trailing.Add(item.Path);
            var dot = name.IndexOf('.');
            var stem = dot > 0 ? name[..dot] : name;
            if (devices.Contains(stem)) deviceNames.Add(item.Path);
            if (!lowerIndex.TryGetValue(item.Path.ToLowerInvariant(), out var names))
            {
                names = [];
                lowerIndex.Add(item.Path.ToLowerInvariant(), names);
            }
            names.Add(item.Path);
        }
        var collisions = lowerIndex.Where(pair => pair.Value.Count > 1)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new { Key = pair.Key, Paths = pair.Value.OrderBy(path => path, StringComparer.Ordinal).ToArray() }).ToArray();
        return new
        {
            ReservedChars = reservedChars,
            DeviceNames = deviceNames,
            TrailingDotSpace = trailing,
            ControlChars = control,
            Collisions = collisions,
            ViolationCount = reservedChars.Count + deviceNames.Count + trailing.Count + control.Count + collisions.Length
        };
    }

    private static bool IsProductionFile(string path)
    {
        if (!path.StartsWith("src/core/", StringComparison.Ordinal) && !path.StartsWith("src/server/", StringComparison.Ordinal))
        {
            return false;
        }
        string[] exclusions = ["Tests", "Benchmarks", "Example", "Examples", "Profiling", "AOTSmoke", "SourceGen"];
        return !path.Split('/').Any(segment => exclusions.Any(exclusion => segment.Contains(exclusion, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsTestOrBenchmarkFile(string path)
        => path.Split('/').Any(segment => segment.Contains("Tests", StringComparison.OrdinalIgnoreCase) || segment.Contains("Benchmarks", StringComparison.OrdinalIgnoreCase));

    private static Matcher? CreateMatcher(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddInclude(pattern.Replace('\\', '/'));
        return matcher;
    }
}
