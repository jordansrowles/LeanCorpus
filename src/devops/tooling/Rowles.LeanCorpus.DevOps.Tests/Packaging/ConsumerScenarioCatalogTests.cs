using Rowles.LeanCorpus.DevOps.Packaging;

namespace Rowles.LeanCorpus.DevOps.Tests.Packaging;

public sealed class ConsumerScenarioCatalogTests
{
    [Fact]
    public void AllScopeCoversEveryShippingConsumerAcrossBothFrameworks()
    {
        var repositoryRoot = FindRepositoryRoot();
        var policy = PackagePolicyReader.Read(Path.Combine(repositoryRoot, ".config/devops/package-policy.json"), repositoryRoot);
        var scenarios = ConsumerScenarioCatalog.Create(policy, "all", repositoryRoot);

        Assert.Equal(48, scenarios.Count);
        Assert.Equal(2, scenarios.Count(static scenario => scenario.Kind == "client" && scenario.Sdk == "Microsoft.NET.Sdk"));
        Assert.Equal(2, scenarios.Count(static scenario => scenario.Kind == "admin-ui"));
        Assert.All(scenarios.Where(static scenario => scenario.Kind == "admin-ui-di"),
            static scenario => Assert.Equal(["LeanCorpus", "LeanCorpus.Server.AdminUI.DI"], scenario.PackageIds));
        Assert.Equal(2, scenarios.Count(static scenario => scenario.Kind == "security"));
        Assert.All(scenarios.Where(static scenario => scenario.Kind is "dependency-injection" or "options"),
            static scenario => Assert.Equal(["LeanCorpus", scenario.PackageId], scenario.PackageIds));
        Assert.Equal(4, scenarios.Count(static scenario => scenario.Kind is "dependency-injection" or "options"));
        Assert.Equal(new[] { "net10.0", "net11.0" }, scenarios.Select(static scenario => scenario.Framework).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(2, scenarios.Count(static scenario => scenario.RuntimeKind == "core"));
        Assert.Equal(6, scenarios.Count(static scenario => scenario.RuntimeKind == "compression"));
        Assert.Equal(2, scenarios.Count(static scenario => scenario.Kind == "sourcegen"));
        Assert.Equal(2, scenarios.Count(static scenario => scenario.Kind == "nativeabi" && scenario.PackageIds.SequenceEqual(new[] { "Rowles.NativeABI" })));
        // Each language pack is restored with LeanCorpus, registered and used (ADR056).
        Assert.Equal(8, scenarios.Count(static scenario => scenario.Kind.StartsWith("lexicon-", StringComparison.Ordinal)));
        Assert.All(scenarios.Where(static scenario => scenario.Kind.StartsWith("lexicon-", StringComparison.Ordinal)),
            static scenario => Assert.Equal(["LeanCorpus", scenario.PackageId], scenario.PackageIds));
        Assert.Contains(scenarios, static scenario => scenario.Kind == "server-local-launcher" && scenario.Sdk == "Microsoft.NET.Sdk");
        Assert.Contains(scenarios, static scenario => scenario.Kind == "orchard" && scenario.ExternalReferences.Contains("OrchardCore.Application.Cms.Targets"));
        Assert.Equal(policy.Packages.SelectMany(static package => new[] { package.PackageId + " net10.0", package.PackageId + " net11.0" }).Order(StringComparer.Ordinal),
            scenarios.Select(static scenario => scenario.PackageId + " " + scenario.Framework).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CompressionScopeContainsOnlyCodecConsumersAcrossBothFrameworks()
    {
        var repositoryRoot = FindRepositoryRoot();
        var policy = PackagePolicyReader.Read(Path.Combine(repositoryRoot, ".config/devops/package-policy.json"), repositoryRoot);
        var scenarios = ConsumerScenarioCatalog.Create(policy, "compression", repositoryRoot);

        Assert.Equal(6, scenarios.Count);
        Assert.All(scenarios, static scenario => Assert.StartsWith("compression-", scenario.Name, StringComparison.Ordinal));
        Assert.Equal(3, scenarios.Select(static scenario => scenario.PackageId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(scenarios.GroupBy(static scenario => scenario.PackageId), static package =>
            Assert.Equal(["net10.0", "net11.0"], package.Select(static scenario => scenario.Framework).Order(StringComparer.Ordinal)));
        Assert.All(scenarios, static scenario => Assert.Equal(["LeanCorpus", scenario.PackageId], scenario.PackageIds));
    }

    [Fact]
    public void IncompatibleCoreVersionComesFromTheCompressionContractNotTheApiBaseline()
    {
        var repositoryRoot = FindRepositoryRoot();
        var policy = PackagePolicyReader.Read(Path.Combine(repositoryRoot, ".config/devops/package-policy.json"), repositoryRoot);
        var rebaselined = policy.Packages.Select(entry => entry.PackageId == "LeanCorpus"
            ? entry with { BaselineVersion = null }
            : entry).ToArray();

        var scenarios = ConsumerScenarioCatalog.Create(policy with { Packages = rebaselined }, "compression", repositoryRoot);

        Assert.All(scenarios, scenario => Assert.Equal(policy.CompressionContract.IncompatibleCoreVersion, scenario.IncompatibleCoreVersion));
        var other = policy with { CompressionContract = policy.CompressionContract with { IncompatibleCoreVersion = "3.0.7" } };
        var changed = ConsumerScenarioCatalog.Create(other, "compression", repositoryRoot);
        Assert.NotEmpty(changed);
        Assert.All(changed, static scenario => Assert.Equal("3.0.7", scenario.IncompatibleCoreVersion));
    }

    [Fact]
    public void ConsumerFrameworkCasesFollowEachPolicyPackageTarget()
    {
        var repositoryRoot = FindRepositoryRoot();
        var policy = PackagePolicyReader.Read(Path.Combine(repositoryRoot, ".config/devops/package-policy.json"), repositoryRoot);
        var narrowedText = policy.Packages.Select(entry => entry.PackageId == "Rowles.Text"
            ? entry with { ExpectedFrameworks = ["net11.0"] }
            : entry).ToArray();

        var scenarios = ConsumerScenarioCatalog.Create(policy with { Packages = narrowedText }, "all", repositoryRoot);

        Assert.Equal("net11.0", Assert.Single(scenarios, static scenario => scenario.PackageId == "Rowles.Text").Framework);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(Environment.CurrentDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, ".config/devops/package-policy.json")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("The LeanCorpus package policy was not found from the current test directory.");
    }
}
