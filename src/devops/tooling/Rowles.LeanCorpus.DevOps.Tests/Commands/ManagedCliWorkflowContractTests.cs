using System.CommandLine;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.DevOps.Repository;

namespace Rowles.LeanCorpus.DevOps.Tests.Commands;

public sealed class ManagedCliWorkflowContractTests
{
    [Fact]
    public void ActiveCiTestAndAotInvocationsUseRegisteredManagedOptions()
    {
        var checkout = RepositoryPaths.Resolve(null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        string[] relativeFiles =
        [
            ".github/workflows/build.yml",
            ".github/workflows/pull-request.yml",
            ".github/workflows/test-stress.yml",
            ".github/workflows/test-diagnostics.yml"
        ];
        var invocations = relativeFiles
            .SelectMany(relativePath => ExtractInvocations(checkout.RepositoryRoot, relativePath))
            .ToArray();

        Assert.NotEmpty(invocations);
        Assert.Contains(invocations, invocation => invocation.Command == "test");
        Assert.Contains(invocations, invocation => invocation.Command == "aot");

        // The options that the command line of this very build knows, with those of its subcommands.
        var root = Program.BuildRootCommand(new CommandLineContractTests.RecordingCommandHandler());
        var registered = root.Subcommands.Where(static command => command.Name is "test" or "aot")
            .ToDictionary(static command => command.Name, OptionsOf, StringComparer.Ordinal);
        Assert.Contains("--hang-timeout", registered["test"]);
        Assert.DoesNotContain("--hang-timeout", registered["aot"]);
        foreach (var invocation in invocations)
        {
            var allowedOptions = registered[invocation.Command];
            string[] invalidOptions = ExtractOptions(invocation.Arguments)
                .Where(option => !allowedOptions.Contains(option))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            Assert.True(invalidOptions.Length == 0,
                $"{invocation.Source} invokes managed '{invocation.Command}' with unsupported option(s): {string.Join(", ", invalidOptions)}.");
        }

        Assert.Contains(invocations, invocation => invocation.Source.EndsWith("build.yml", StringComparison.Ordinal) &&
            invocation.Command == "test" && ExtractOptions(invocation.Arguments).Contains("--hang-timeout", StringComparer.Ordinal));
        Assert.Contains(invocations, invocation => invocation.Source.EndsWith("build.yml", StringComparison.Ordinal) &&
            invocation.Command == "aot" && ExtractOptions(invocation.Arguments).Contains("--rid", StringComparer.Ordinal));
        Assert.Contains(invocations, invocation => invocation.Source.EndsWith("test-stress.yml", StringComparison.Ordinal) &&
            ExtractOptions(invocation.Arguments).Contains("--hang-timeout", StringComparer.Ordinal));
        Assert.Contains(invocations, invocation => invocation.Source.EndsWith("test-diagnostics.yml", StringComparison.Ordinal) &&
            ExtractOptions(invocation.Arguments).Contains("--filter", StringComparer.Ordinal));
    }

    /// <summary>
    /// The Snowball conformance tests fail, rather than skip, when the downloaded French and Italian
    /// word lists are missing, so every CI job that can run the Text suite must fetch them first.
    /// </summary>
    [Fact]
    public void JobsThatRunTextTestsFetchTheSnowballWordListsFirst()
    {
        var checkout = RepositoryPaths.Resolve(null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        string[] relativeFiles = [".github/workflows/build.yml", ".github/workflows/test-stress.yml", ".github/workflows/test-diagnostics.yml"];
        var checkedJobs = new List<string>();
        foreach (var relativePath in relativeFiles)
        {
            string content = File.ReadAllText(Path.Combine(checkout.RepositoryRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            foreach (Match job in Regex.Matches(content, @"(?ms)^  (?<name>[a-z][a-z0-9-]*):\s*$(?<body>.*?)(?=^  [a-z][a-z0-9-]*:\s*$|\z)",
                RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout))
            {
                string body = job.Groups["body"].Value;
                var runsText = Regex.Match(body, @"devops(?:\.exe)?['""]?\s+(?:test\s+(?:all|text|affected|\$)|coverage\b)|TEST_SUITE",
                    RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout);
                if (!runsText.Success)
                    continue;

                string name = $"{relativePath}:{job.Groups["name"].Value}";
                int fetch = body.IndexOf("snowball fetch-data", StringComparison.Ordinal);
                Assert.True(fetch >= 0 && fetch < runsText.Index, $"{name} runs Text-capable tests without fetching the Snowball word lists first.");
                int stepStart = body.LastIndexOf("\n      - ", fetch, StringComparison.Ordinal);
                int stepEnd = body.IndexOf("\n      - ", fetch, StringComparison.Ordinal);
                Assert.True(stepStart >= 0 && stepEnd > fetch, $"The step of {name} that fetches the word lists was not found.");
                string step = body[stepStart..stepEnd];
                Assert.DoesNotContain(" if:", step, StringComparison.Ordinal);
                Assert.DoesNotContain("continue-on-error", step, StringComparison.Ordinal);
                checkedJobs.Add(name);
            }
        }

        Assert.Contains(".github/workflows/build.yml:linux-tests", checkedJobs);
        Assert.Contains(".github/workflows/build.yml:windows-tests", checkedJobs);
        Assert.Contains(".github/workflows/build.yml:coverage", checkedJobs);
        Assert.Contains(checkedJobs, static job => job.StartsWith(".github/workflows/test-stress.yml:", StringComparison.Ordinal));
        Assert.Contains(checkedJobs, static job => job.StartsWith(".github/workflows/test-diagnostics.yml:", StringComparison.Ordinal));
        Assert.Contains("snowball verify", File.ReadAllText(Path.Combine(checkout.RepositoryRoot, ".github", "workflows", "build.yml")), StringComparison.Ordinal);
    }

    private static HashSet<string> OptionsOf(Command command)
        => command.Options.SelectMany(static option => option.Aliases.Append(option.Name))
            .Concat(command.Subcommands.SelectMany(OptionsOf))
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<ManagedInvocation> ExtractInvocations(string repositoryRoot, string relativePath)
    {
        string path = Path.Combine(repositoryRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        string content = File.ReadAllText(path);

        foreach (Match match in Regex.Matches(content,
            @"(?m)^\s*(?:run:\s*)?(?:&\s*\$managedHost\s+|\./devops(?:\.exe)?\s+)(?<command>test|aot)\b(?<arguments>[^\r\n]*)",
            RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout))
        {
            yield return new ManagedInvocation(relativePath, match.Groups["command"].Value, match.Value);
        }

        foreach (Match match in Regex.Matches(content,
            @"(?m)^\s*&\s*\$powerShell\.Source\s+-NoProfile\s+-File\s+\$dispatcher\s+(?<command>test|aot)\b[^\r\n]*",
            RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout))
        {
            yield return new ManagedInvocation(relativePath, match.Groups["command"].Value, match.Value);
        }

        foreach (Match match in Regex.Matches(content,
            @"(?s)\$testArgs\s*=\s*@\((?<arguments>.*?)&\s*\$managedHost\s+@testArgs",
            RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout))
        {
            string arguments = match.Groups["arguments"].Value;
            if (Regex.IsMatch(arguments, @"'test'|""test""", RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout))
                yield return new ManagedInvocation(relativePath, "test", arguments);
        }
    }

    private static string[] ExtractOptions(string arguments)
        => Regex.Matches(arguments, @"(?<![A-Za-z0-9_])--(?<name>[A-Za-z][A-Za-z0-9-]*)", RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout)
            .Select(match => "--" + match.Groups["name"].Value)
            .ToArray();

    private sealed record ManagedInvocation(string Source, string Command, string Arguments);
}
