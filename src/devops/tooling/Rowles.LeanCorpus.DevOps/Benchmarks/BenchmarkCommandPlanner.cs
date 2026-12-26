using System.Collections.Immutable;
using Rowles.LeanCorpus.DevOps.Commands;
using Rowles.LeanCorpus.DevOps.Configuration;

namespace Rowles.LeanCorpus.DevOps.Benchmarks;

internal static class BenchmarkCommandPlanner
{
    public static BenchmarkExecutionPlan Create(
        BenchmarkCommandOptions options,
        DevOpsConfiguration configuration,
        string repositoryRoot,
        IReadOnlyList<string>? changedPaths = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);

        var requestedSuite = options.Suite.Trim().ToLowerInvariant();
        var suite = ResolveSuiteId(configuration, requestedSuite, out var suiteDescriptor);
        bool hasCaseSelectors = HasCaseSelectors(options);
        var dataset = string.IsNullOrWhiteSpace(options.Dataset)
            ? configuration.DefaultBenchmarkDataset
            : options.Dataset.Trim().ToLowerInvariant();
        var resolvedOptions = options with { Dataset = dataset };
        if (suite == "affected")
        {
            if (hasCaseSelectors)
                throw new InvalidOperationException("Affected benchmark selection cannot be combined with semantic case selectors.");
            if (changedPaths is null)
                throw new InvalidOperationException("Affected benchmark selection requires a working-tree change inventory.");
            return CreateAffected(resolvedOptions, configuration, repositoryRoot, changedPaths);
        }

        var strategyName = options.Strategy.Trim().ToLowerInvariant();
        if (suite == "remote")
            throw new InvalidOperationException($"The benchmark '{suite}' workflow requires the managed benchmark command route.");
        if (suite != "all" && !configuration.BenchmarkProjects.ContainsKey(suite) && suiteDescriptor is null)
            throw new InvalidOperationException($"Unknown benchmark suite '{suite}'. Use --list to see available suites.");
        if (!configuration.BenchmarkStrategies.TryGetValue(strategyName, out var strategy))
            throw new InvalidOperationException($"Unknown benchmark strategy '{strategyName}'. Use --list to see available strategies.");
        if (options.TimeoutMinutes is int timeoutMinutes && timeoutMinutes is < 1 or > BenchmarkStrategyConfiguration.MaximumTimeoutMinutes)
        {
            throw new InvalidOperationException(
                $"Timeout must be between 1 and {BenchmarkStrategyConfiguration.MaximumTimeoutMinutes} minutes.");
        }
        var timeoutBudget = new BenchmarkTimeoutBudget(
            options.TimeoutMinutes ?? strategy.AggregateTimeoutMinutes,
            strategy.BuildTimeoutMinutes,
            strategy.ProjectTimeoutMinutes,
            options.TimeoutMinutes is null ? "strategy" : "command-line");
        if (options.DocumentCount < 0)
            throw new InvalidOperationException("Document count cannot be negative.");
        if (options.BookCount < 1)
            throw new InvalidOperationException("Gutenberg book count must be a positive integer.");
        if (dataset != configuration.DefaultBenchmarkDataset && !configuration.BenchmarkDatasets.ContainsKey(dataset))
        {
            var supportedDatasets = new[] { configuration.DefaultBenchmarkDataset }
                .Concat(configuration.BenchmarkDatasets.Keys)
                .OrderBy(static value => value, StringComparer.Ordinal);
            throw new InvalidOperationException($"Unknown benchmark dataset '{dataset}'. Choose {string.Join(" or ", supportedDatasets)}.");
        }
        if (options.SourceManifest is not null && string.IsNullOrWhiteSpace(options.SourceManifest))
            throw new InvalidOperationException("Source manifest must be a non-empty path when specified.");

        var selectedProjects = ResolveProjects(configuration, suite, suiteDescriptor);
        var areaNames = SplitNames(options.Area);
        var groupNames = SplitNames(options.Group);
        if ((areaNames.Length != 0 || groupNames.Length != 0) && !hasCaseSelectors && suite is not ("core" or "text"))
            throw new InvalidOperationException("Area and group selection require the core or text benchmark suite.");
        if ((areaNames.Length != 0 || groupNames.Length != 0) && !hasCaseSelectors && selectedProjects.Any(project =>
                !configuration.BenchmarkProjects[project].Capabilities.Contains("Groups", StringComparer.Ordinal)))
            throw new InvalidOperationException("Area and group selection require a benchmark project with group support.");
        if ((areaNames.Length != 0 || groupNames.Length != 0) && options.PrepareData)
            throw new InvalidOperationException("PrepareData cannot be combined with area or group selection.");
        if (dataset == "wikipedia")
        {
            if (!configuration.BenchmarkDatasets.TryGetValue("wikipedia", out var wikipediaSuites) || !wikipediaSuites.Contains(suite, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Suite '{suite}' is not supported with the Wikipedia reference dataset.");
            if (areaNames.Length != 0 || groupNames.Length != 0)
                throw new InvalidOperationException("Area and group selection are not supported with the Wikipedia reference dataset.");
            if (options.PrepareData)
                throw new InvalidOperationException("PrepareData is not supported with the Wikipedia reference dataset.");
            if (suite is "merge" or "flush" && ContainsFilter(options.Arguments))
                throw new InvalidOperationException($"Wikipedia '{suite}' runs select only the plain-text benchmark method; custom filters are not supported.");
        }
        else if (options.ReferencePath is not null)
        {
            throw new InvalidOperationException("ReferencePath requires the Wikipedia dataset.");
        }

        var needsGutenbergData = NeedsGutenbergData(configuration, suiteDescriptor, selectedProjects, options.Arguments);
        if (options.PrepareData && !needsGutenbergData)
            throw new InvalidOperationException($"PrepareData is not required or supported for benchmark suite '{suite}'.");

        if ((areaNames.Length != 0 || groupNames.Length != 0) && ContainsFilter(options.Arguments) && !hasCaseSelectors)
            throw new InvalidOperationException("A custom BenchmarkDotNet filter cannot be combined with area or group selection.");
        if (suiteDescriptor is { BenchmarkClasses.IsDefaultOrEmpty: false } && ContainsFilter(options.Arguments) && !hasCaseSelectors)
            throw new InvalidOperationException("A custom BenchmarkDotNet filter cannot be combined with a configured benchmark class selection.");

        foreach (var projectKey in selectedProjects)
        {
            if (!configuration.BenchmarkProjects[projectKey].Frameworks.Contains(options.Framework, StringComparer.Ordinal))
                throw new InvalidOperationException($"Benchmark project '{projectKey}' does not support framework '{options.Framework}'.");
        }

        var documentCount = options.DocumentCount > 0 ? options.DocumentCount : strategy.DocCount;
        if (options.Controlled)
        {
            if (documentCount <= 0)
                documentCount = 1000;
        }
        if (dataset == "wikipedia" && documentCount > 20_000)
            throw new InvalidOperationException($"The Wikipedia reference contains 20,000 records; requested document count {documentCount} exceeds that limit.");
        var corpusOnly = options.CorpusOnly || suiteDescriptor?.CorpusOnly == true ||
            (options.Controlled && (suiteDescriptor?.ControlledCorpusOnly ?? true));
        var referencePath = dataset == "wikipedia"
            ? ResolvePath(repositoryRoot, options.ReferencePath ?? "artifacts/dataforge/reference/leancorpus-wikipedia-en-v1")
            : null;

        if (hasCaseSelectors)
        {
            var selection = SelectCaseMethods(configuration, options, dataset, selectedProjects, suiteDescriptor, areaNames, groupNames);
            var passThrough = RemoveFilterArguments(options.Arguments);
            var selectedInvocations = selection.Methods.Select(method =>
            {
                int? invocationDocumentCount = ReadSingleDocumentCount(method.ParameterValues);
                int argumentDocumentCount = method.ParameterValues.ContainsKey("DocumentCount")
                    ? invocationDocumentCount ?? 0
                    : documentCount;
                string filter = $"*{method.Family.BenchmarkClass}.{method.Method}";
                int? effectiveInvocationDocumentCount = method.ParameterValues.ContainsKey("DocumentCount")
                    ? invocationDocumentCount
                    : documentCount;
                return new BenchmarkInvocation(
                    method.Family.Project,
                    GetProjectPath(configuration, method.Family.Project, repositoryRoot),
                    BuildArguments(method.Family.Project,
                        method.Family.Project,
                        strategy.Job, passThrough,
                        argumentDocumentCount, corpusOnly, options.GcDump, dataset, method.Family.BenchmarkClass, filter,
                        exactBenchmarkClass: method.Family.Project == "core"),
                    method.Family.BenchmarkClass,
                    filter)
                {
                    ParameterValues = method.ParameterValues,
                    DocumentCount = effectiveInvocationDocumentCount
                };
            }).ToArray();
            int plannedDocumentCount = ResolveSelectedDocumentCount(selection.Methods, documentCount);
            return new BenchmarkExecutionPlan(suite, strategyName, options.Framework, dataset, plannedDocumentCount,
                corpusOnly, referencePath, selectedInvocations, [], [])
            {
                TimeoutBudget = timeoutBudget,
                BenchmarkDotNetArguments = RemoveFilterArguments(options.Arguments).ToArray(),
                SelectedCaseIds = selection.Methods.Select(static method => method.Family.Id)
                    .Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal).ToArray(),
                SelectedCaseCount = selection.CaseCount,
                CaseBudget = options.MaxCases,
                ExcludedWorkloads = ResolveExcludedWorkloads(configuration, suite, selectedProjects)
            };
        }

        var invocations = new List<BenchmarkInvocation>();

        foreach (var project in selectedProjects)
        {
            var benchmarks = areaNames.Length == 0 && groupNames.Length == 0
                ? []
                : SelectBenchmarks(configuration, project, areaNames, groupNames);
            if (areaNames.Length != 0 || groupNames.Length != 0)
            {
                if (benchmarks.Length == 0)
                    throw new InvalidOperationException($"No benchmark groups matched suite '{suite}', Area='{options.Area}', Group='{options.Group}'.");
                foreach (var benchmark in benchmarks)
                {
                    invocations.Add(new BenchmarkInvocation(project, GetProjectPath(configuration, project, repositoryRoot),
                        BuildArguments(project, suite, strategy.Job, options.Arguments, documentCount, corpusOnly, options.GcDump, dataset, benchmark), benchmark));
                }
            }
            else if (suiteDescriptor is { BenchmarkClasses.IsDefaultOrEmpty: false } && suiteDescriptor.Project.Equals(project, StringComparison.Ordinal))
            {
                foreach (var benchmark in suiteDescriptor.BenchmarkClasses)
                {
                    invocations.Add(new BenchmarkInvocation(project, GetProjectPath(configuration, project, repositoryRoot),
                        BuildArguments(project, suite, strategy.Job, options.Arguments, documentCount, corpusOnly, options.GcDump, dataset, benchmark), benchmark));
                }
            }
            else
            {
                invocations.Add(new BenchmarkInvocation(project, GetProjectPath(configuration, project, repositoryRoot),
                    BuildArguments(project, suite, strategy.Job, options.Arguments, documentCount, corpusOnly, options.GcDump, dataset, null)));
            }
        }

        return new BenchmarkExecutionPlan(suite, strategyName, options.Framework, dataset, documentCount, corpusOnly, referencePath,
            invocations.ToImmutableArray(), [], [])
        {
            TimeoutBudget = timeoutBudget,
            BenchmarkDotNetArguments = RemoveFilterArguments(options.Arguments).ToArray(),
            ExcludedWorkloads = ResolveExcludedWorkloads(configuration, suite, selectedProjects)
        };
    }

    internal static IReadOnlyList<BenchmarkExcludedWorkload> ResolveExcludedWorkloads(
        DevOpsConfiguration configuration,
        string suite,
        IReadOnlyList<string> selectedProjects)
    {
        bool includePrimary = suite is "all" or "all-with-explicit";
        bool includeExplicit = suite is "explicit" or "all-with-explicit";
        if (!includePrimary && !includeExplicit)
            return [];

        var selectedProjectSet = selectedProjects.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return configuration.BenchmarkSuites
            .Where(pair => !pair.Value.IsSelector && selectedProjectSet.Contains(pair.Value.Project))
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
            {
                var descriptor = pair.Value;
                bool includeInAll = descriptor.IncludeInAll ?? (!descriptor.ExplicitOnly && !descriptor.RequiresGutenbergData);
                bool includeWithExplicit = descriptor.IncludeWithExplicit ?? descriptor.ExplicitOnly;
                bool selected = (includePrimary && includeInAll) || (includeExplicit && includeWithExplicit);
                var reason = descriptor.ExplicitOnly || (!includeInAll && includeWithExplicit)
                    ? "explicit-only"
                    : descriptor.RequiresGutenbergData
                        ? "requires-gutenberg-data"
                        : "outside-selector";
                var classes = descriptor.RegisteredClasses.IsDefaultOrEmpty ? descriptor.BenchmarkClasses : descriptor.RegisteredClasses;
                return (pair.Key, descriptor.Project, BenchmarkClasses: classes, Selected: selected, Reason: reason);
            })
            .Where(static item => !item.Selected)
            .Select(static item => new BenchmarkExcludedWorkload(
                item.Key,
                item.Project,
                item.BenchmarkClasses,
                "excluded",
                item.Reason,
                item.Key))
            .ToArray();
    }

    private static bool HasCaseSelectors(BenchmarkCommandOptions options)
        => !string.IsNullOrWhiteSpace(options.Profile) || !string.IsNullOrWhiteSpace(options.Case) ||
           !string.IsNullOrWhiteSpace(options.Engine) || !string.IsNullOrWhiteSpace(options.WorkloadId);

    private static BenchmarkCaseSelection SelectCaseMethods(
        DevOpsConfiguration configuration,
        BenchmarkCommandOptions options,
        string dataset,
        IReadOnlyList<string> selectedProjects,
        BenchmarkSuiteConfiguration? suiteDescriptor,
        IReadOnlyList<string> areas,
        IReadOnlyList<string> groups)
    {
        if (options.MaxCases is < 1 or > 64)
            throw new InvalidOperationException("MaxCases must be between 1 and 64 for bounded manifest selection.");

        string[] profiles = SplitNames(options.Profile);
        string[] caseIds = SplitNames(options.Case);
        string[] engines = SplitNames(options.Engine);
        string[] workloads = SplitNames(options.WorkloadId);
        string[] filterPatterns = ExtractFilterPatterns(options.Arguments).ToArray();
        var allowedClasses = suiteDescriptor is { BenchmarkClasses.IsDefaultOrEmpty: false }
            ? suiteDescriptor.BenchmarkClasses.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var candidates = configuration.BenchmarkCases
            .Where(family => selectedProjects.Contains(family.Project, StringComparer.OrdinalIgnoreCase))
            .Where(family => allowedClasses is null || allowedClasses.Contains(family.BenchmarkClass))
            .Where(family => dataset != "wikipedia" || family.DatasetProfile.StartsWith("wikipedia", StringComparison.OrdinalIgnoreCase))
            .Where(family => profiles.Length == 0 || profiles.Contains(family.DatasetProfile, StringComparer.OrdinalIgnoreCase))
            .Where(family => caseIds.Length == 0 || caseIds.Contains(family.Id, StringComparer.OrdinalIgnoreCase))
            .Where(family => engines.Length == 0 || engines.Contains(family.EngineId, StringComparer.OrdinalIgnoreCase))
            .Where(family => workloads.Length == 0 || workloads.Contains(family.WorkloadId, StringComparer.OrdinalIgnoreCase))
            .Where(family => areas.Count == 0 || areas.Contains(family.Category, StringComparer.OrdinalIgnoreCase))
            .Where(family => MatchesGroupSelection(family, groups, configuration))
            .ToArray();

        var selectedMethods = candidates
            .SelectMany(family => family.BenchmarkMethods
                .Where(method => filterPatterns.Length == 0 || filterPatterns.Any(pattern =>
                    System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                        pattern, $"{family.BenchmarkClass}.{method}", ignoreCase: true)))
                .Select(method => CreateSelectedCaseMethod(family, method, options.DocumentCount)))
            .OrderBy(static selected => selected.Family.Project, StringComparer.Ordinal)
            .ThenBy(static selected => selected.Family.BenchmarkClass, StringComparer.Ordinal)
            .ThenBy(static selected => selected.Method, StringComparer.Ordinal)
            .ToArray();
        if (selectedMethods.Length == 0)
            throw new InvalidOperationException("No benchmark cases remain after intersecting suite, profile, case, engine, area, group, dataset, and filter selectors.");
        long selectedCaseCount = selectedMethods.Sum(static selected => selected.CaseCount);
        if (selectedCaseCount > options.MaxCases)
            throw new InvalidOperationException($"The selection contains {selectedCaseCount} benchmark cases, above the --max-cases budget of {options.MaxCases}. Narrow the selection or raise the budget (maximum 64).");

        return new BenchmarkCaseSelection(selectedMethods, checked((int)selectedCaseCount));
    }

    private static SelectedCaseMethod CreateSelectedCaseMethod(
        BenchmarkCaseConfiguration family,
        string method,
        int requestedDocumentCount)
    {
        var parameterValues = family.ParameterValues;
        if (requestedDocumentCount > 0 && parameterValues.TryGetValue("DocumentCount", out var documentCounts))
        {
            string requested = requestedDocumentCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!documentCounts.Contains(requested, StringComparer.Ordinal))
                throw new InvalidOperationException(
                    $"Requested document count {requestedDocumentCount} does not match the parameter values registered for benchmark case '{family.Id}'.");
            parameterValues = parameterValues.SetItem("DocumentCount", [requested]);
        }

        long caseCount = 1;
        foreach (var values in parameterValues.Values)
        {
            if (values.IsDefaultOrEmpty)
                throw new InvalidOperationException($"Benchmark case '{family.Id}' has an empty parameter value list.");
            caseCount = caseCount > long.MaxValue / values.Length
                ? long.MaxValue
                : caseCount * values.Length;
        }

        return new SelectedCaseMethod(family, method, parameterValues, caseCount);
    }

    private static int? ReadSingleDocumentCount(IReadOnlyDictionary<string, ImmutableArray<string>> parameterValues)
    {
        if (!parameterValues.TryGetValue("DocumentCount", out var values) || values.Length != 1)
            return null;
        return int.TryParse(values[0], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int documentCount) && documentCount > 0
            ? documentCount
            : throw new InvalidOperationException($"Invalid DocumentCount benchmark parameter '{values[0]}'.");
    }

    private static int ResolveSelectedDocumentCount(IReadOnlyList<SelectedCaseMethod> methods, int defaultDocumentCount)
    {
        var selectedCounts = methods.SelectMany(method =>
            method.ParameterValues.TryGetValue("DocumentCount", out var values)
                ? values.Select(value => int.TryParse(value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int parsed) && parsed > 0
                    ? parsed
                    : throw new InvalidOperationException($"Invalid DocumentCount benchmark parameter '{value}'."))
                : [defaultDocumentCount])
            .Distinct()
            .Take(2)
            .ToArray();
        return selectedCounts.Length == 1 ? selectedCounts[0] : 0;
    }

    private static bool MatchesGroupSelection(
        BenchmarkCaseConfiguration family,
        IReadOnlyList<string> groups,
        DevOpsConfiguration configuration)
    {
        if (groups.Count == 0)
            return true;
        foreach (string group in groups)
        {
            if (string.Equals(family.ComparisonGroup, group, StringComparison.OrdinalIgnoreCase))
                return true;
            if (configuration.BenchmarkGroups.TryGetValue(group, out BenchmarkGroupConfiguration? configured) &&
                configured.Project.Equals(family.Project, StringComparison.OrdinalIgnoreCase) &&
                configured.Benchmarks.Contains(family.BenchmarkClass, StringComparer.Ordinal))
                return true;
        }
        return false;
    }

    private static IEnumerable<string> ExtractFilterPatterns(IReadOnlyList<string> arguments)
    {
        for (int index = 0; index < arguments.Count; index++)
        {
            string argument = arguments[index];
            if (argument.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase))
                yield return argument[9..];
            else if (argument.StartsWith("-f=", StringComparison.OrdinalIgnoreCase))
                yield return argument[3..];
            else if (argument.Equals("--filter", StringComparison.OrdinalIgnoreCase) || argument.Equals("-f", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 < arguments.Count && !arguments[index + 1].StartsWith("-", StringComparison.Ordinal))
                    yield return arguments[++index];
            }
        }
    }

    private static string[] RemoveFilterArguments(IReadOnlyList<string> arguments)
    {
        var result = new List<string>(arguments.Count);
        for (int index = 0; index < arguments.Count; index++)
        {
            string argument = arguments[index];
            if (argument.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase) || argument.StartsWith("-f=", StringComparison.OrdinalIgnoreCase))
                continue;
            if (argument.Equals("--filter", StringComparison.OrdinalIgnoreCase) || argument.Equals("-f", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 < arguments.Count && !arguments[index + 1].StartsWith("-", StringComparison.Ordinal))
                    index++;
                continue;
            }
            result.Add(argument);
        }
        return result.ToArray();
    }

    private sealed record SelectedCaseMethod(
        BenchmarkCaseConfiguration Family,
        string Method,
        ImmutableDictionary<string, ImmutableArray<string>> ParameterValues,
        long CaseCount);

    private sealed record BenchmarkCaseSelection(IReadOnlyList<SelectedCaseMethod> Methods, int CaseCount);

    private static BenchmarkExecutionPlan CreateAffected(
        BenchmarkCommandOptions options,
        DevOpsConfiguration configuration,
        string repositoryRoot,
        IReadOnlyList<string> changedPaths)
    {
        if (!options.Dataset.Equals(configuration.DefaultBenchmarkDataset, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Affected benchmark selection supports only the default dataset '{configuration.DefaultBenchmarkDataset}'.");
        if (options.PrepareData)
            throw new InvalidOperationException("Affected benchmark selection cannot prepare benchmark data.");
        if (ContainsFilter(options.Arguments))
            throw new InvalidOperationException("A custom BenchmarkDotNet filter cannot be combined with affected class selection.");

        var baseOptions = options with { Suite = "all", Area = null, Group = null };
        var basePlan = Create(baseOptions, configuration, repositoryRoot);
        var selection = AffectedBenchmarkPlanner.Create(configuration, changedPaths, options.Area, options.Group);
        var invocations = selection.BenchmarksByProject
            .SelectMany(pair => pair.Value.Select(benchmark => new BenchmarkInvocation(
                pair.Key,
                GetProjectPath(configuration, pair.Key, repositoryRoot),
                BuildArguments(pair.Key, pair.Key, configuration.BenchmarkStrategies[basePlan.Strategy].Job,
                    options.Arguments, basePlan.DocumentCount, basePlan.CorpusOnly, options.GcDump,
                    basePlan.Dataset, benchmark), benchmark)))
            .ToArray();

        return basePlan with
        {
            Suite = "affected",
            Invocations = invocations,
            AffectedPaths = selection.ChangedPaths,
            AffectedGroups = selection.MatchedGroups,
            ExcludedWorkloads = []
        };
    }

    private static string[] BuildArguments(
        string project,
        string suite,
        IReadOnlyList<string> jobArguments,
        IReadOnlyList<string> passThrough,
        int documentCount,
        bool corpusOnly,
        bool gcDump,
        string dataset,
        string? benchmarkClass,
        string? benchmarkFilter = null,
        bool exactBenchmarkClass = false)
    {
        var arguments = new List<string>();
        if (project == "core")
        {
            string selectedSuite = exactBenchmarkClass
                ? "all-with-explicit"
                : suite is "all" or "core" ? "all" : suite;
            arguments.AddRange(["--suite", selectedSuite]);
            if (exactBenchmarkClass && benchmarkClass is not null)
                arguments.AddRange(["--benchmark-class", benchmarkClass]);
            if (documentCount > 0)
                arguments.AddRange(["--doccount", documentCount.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            if (corpusOnly)
                arguments.Add("--corpus-only");
            if (gcDump)
                arguments.Add("--gcdump");
            if (dataset == "wikipedia" && suite == "merge")
                arguments.AddRange(["--filter", "*LeanCorpus_Merge_PlainText*"]);
            if (dataset == "wikipedia" && suite == "flush")
                arguments.AddRange(["--filter", "*LeanCorpus_Flush_TextOnly*"]);
            if (benchmarkClass is not null)
                arguments.Add("--");
        }
        arguments.AddRange(jobArguments);
        arguments.AddRange(passThrough);
        if (benchmarkFilter is not null)
            arguments.AddRange(["--filter", benchmarkFilter]);
        else if (benchmarkClass is not null)
            arguments.AddRange(["--filter", $"*{benchmarkClass}*"]);
        return arguments.ToArray();
    }

    private static string[] SelectBenchmarks(
        DevOpsConfiguration configuration,
        string project,
        IReadOnlyList<string> areas,
        IReadOnlyList<string> groups)
    {
        var relevant = configuration.BenchmarkGroups
            .Where(pair => pair.Value.Project.Equals(project, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var knownAreas = relevant.Select(pair => pair.Value.Area).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownGroups = relevant.Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknownArea = areas.FirstOrDefault(area => !knownAreas.Contains(area));
        if (unknownArea is not null)
            throw new InvalidOperationException($"Unknown benchmark area '{unknownArea}' for suite '{project}'.");
        var unknownGroup = groups.FirstOrDefault(group => !knownGroups.Contains(group));
        if (unknownGroup is not null)
            throw new InvalidOperationException($"Unknown benchmark group '{unknownGroup}' for suite '{project}'.");

        return relevant
            .Where(pair => (areas.Count == 0 || areas.Contains(pair.Value.Area, StringComparer.OrdinalIgnoreCase)) &&
                (groups.Count == 0 || groups.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)))
            .SelectMany(pair => pair.Value.Benchmarks)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] SplitNames(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool ContainsFilter(IReadOnlyList<string> arguments)
        => arguments.Any(argument => argument.Equals("--filter", StringComparison.OrdinalIgnoreCase) ||
            argument.Equals("-f", StringComparison.OrdinalIgnoreCase) ||
            argument.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase) ||
            argument.StartsWith("-f=", StringComparison.OrdinalIgnoreCase));

    private static string ResolveSuiteId(DevOpsConfiguration configuration, string requestedSuite,
        out BenchmarkSuiteConfiguration? descriptor)
    {
        if (configuration.BenchmarkSuites.TryGetValue(requestedSuite, out descriptor))
            return requestedSuite;

        foreach (var (suiteId, candidate) in configuration.BenchmarkSuites.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (!candidate.Aliases.Contains(requestedSuite, StringComparer.OrdinalIgnoreCase))
                continue;
            descriptor = candidate;
            return suiteId;
        }

        descriptor = null;
        return requestedSuite;
    }

    private static string[] ResolveProjects(DevOpsConfiguration configuration, string suite,
        BenchmarkSuiteConfiguration? suiteDescriptor)
    {
        if (suite == "all")
        {
            return configuration.BenchmarkProjects
                .Where(static pair => pair.Value.IncludeInAll)
                .Select(static pair => pair.Key)
                .OrderBy(static key => key, StringComparer.Ordinal)
                .ToArray();
        }

        if (suite == "all-with-explicit")
        {
            return configuration.BenchmarkProjects
                .Where(static pair => pair.Value.IncludeWithExplicit)
                .Select(static pair => pair.Key)
                .OrderBy(static key => key, StringComparer.Ordinal)
                .ToArray();
        }

        if (configuration.BenchmarkProjects.ContainsKey(suite))
            return [suite];

        if (suiteDescriptor is null || !configuration.BenchmarkProjects.ContainsKey(suiteDescriptor.Project))
            throw new InvalidOperationException($"Benchmark suite '{suite}' refers to an unavailable project.");
        return [suiteDescriptor.Project];
    }

    private static bool NeedsGutenbergData(DevOpsConfiguration configuration, BenchmarkSuiteConfiguration? suite,
        IReadOnlyList<string> selectedProjects, IReadOnlyList<string> arguments)
        => suite?.RequiresGutenbergData == true ||
            (selectedProjects.Any(project => configuration.BenchmarkProjects[project].Capabilities.Contains("Gutenberg", StringComparer.Ordinal)) &&
                arguments.Any(argument => argument.Contains("GutenbergAnalysisBenchmarks", StringComparison.OrdinalIgnoreCase)));

    private static string GetProjectPath(DevOpsConfiguration configuration, string project, string repositoryRoot)
        => Path.Combine(repositoryRoot, configuration.BenchmarkProjects[project].Project.Replace('/', Path.DirectorySeparatorChar));

    private static string ResolvePath(string repositoryRoot, string path)
        => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(repositoryRoot, path));
}
