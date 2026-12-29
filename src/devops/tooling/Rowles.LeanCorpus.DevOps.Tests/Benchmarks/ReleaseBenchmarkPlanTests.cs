using Rowles.LeanCorpus.DevOps.Benchmarks;

namespace Rowles.LeanCorpus.DevOps.Tests.Benchmarks;

public sealed class ReleaseBenchmarkPlanTests
{
    private static readonly ReleaseMatrix Matrix = new(1,
        [new("1.3.0", true), new("2.1.0"), new("2.1.1", true), new("4.1.0", true)], ["1.0.0", "2.1.0"], "4.8.0-beta00018");

    [Fact]
    public void Control_runs_first_and_last_around_versions_in_release_order()
    {
        var passes = ReleaseBenchmarkPlan.Create(Matrix, "latest-minors");

        Assert.Equal(
            ["lucenenet-first", "leancorpus-1.3.0", "leancorpus-2.1.1", "leancorpus-4.1.0", "rowles-text-1.0.0", "rowles-text-2.1.0", "lucenenet-last"],
            passes.Select(static pass => pass.Label));
        Assert.Equal(passes[0] with { Label = passes[^1].Label }, passes[^1]);
        Assert.Equal("leancorpus-4.1.0", passes[0].BuildKey);
        Assert.Equal("lucenenet", passes[0].Engine);
    }

    [Fact]
    public void All_includes_patch_releases_and_a_list_keeps_release_order()
    {
        Assert.Equal(["1.3.0", "2.1.0", "2.1.1", "4.1.0"], ReleaseBenchmarkPlan.Create(Matrix, "all")
            .Where(static pass => pass.Engine == "leancorpus").Select(static pass => pass.EngineVersion));
        Assert.Equal(["1.3.0", "4.1.0"], ReleaseBenchmarkPlan.Create(Matrix, "4.1.0, 1.3.0")
            .Where(static pass => pass.Engine == "leancorpus").Select(static pass => pass.EngineVersion));
    }

    [Theory]
    [InlineData("9.9.9")]
    [InlineData("4.1.0,9.9.9")]
    [InlineData(",")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" , ")]
    public void Unknown_or_empty_selection_is_rejected(string selection)
        => Assert.Throws<ArgumentException>(() => ReleaseBenchmarkPlan.Create(Matrix, selection));

    [Fact]
    public void Drift_reports_only_movement_beyond_the_threshold_largest_first()
    {
        var first = new Dictionary<string, double> { ["steady"] = 100, ["slower"] = 100, ["faster"] = 100, ["just-over"] = 100, ["only-first"] = 100 };
        var last = new Dictionary<string, double> { ["steady"] = 104, ["slower"] = 110, ["faster"] = 80, ["just-over"] = 94 };

        Assert.Equal(["faster", "slower", "just-over"], ReleaseBenchmarkPlan.FindDrift(first, last).Select(static drift => drift.Measurement));
    }

    [Theory]
    [InlineData("""{"scenario":"ingest","reason":"Broken."}""")]
    [InlineData("""{"scenario":"term","reason":" "}""")]
    [InlineData("""{"scenario":"term","reason":"Broken.","fixedIn":"1.0.0"}""")]
    [InlineData("""{"scenario":"term","reason":"Broken.","fixedIn":"9.9.9"}""")]
    public void Known_failure_that_cannot_be_honoured_is_rejected(string failure)
    {
        var root = RepositoryTemporaryStorage.NewPath("devops-tests", "release-matrix-");
        var path = Path.Combine(root, ReleaseMatrix.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, $$"""
                {"schemaVersion":1,"leancorpus":[{"version":"1.0.0"},{"version":"1.1.0","knownFailures":[{{failure}}]}],"rowlesText":[],"luceneNet":"4.8.0"}
                """);
            Assert.Throws<InvalidDataException>(() => ReleaseMatrix.Load(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Checked_in_matrix_is_valid_and_selects_one_version_per_minor()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, ReleaseMatrix.RelativePath)))
            root = root.Parent;
        Assert.NotNull(root);

        var minors = ReleaseMatrix.Load(root.FullName).Leancorpus.GroupBy(static entry => Version.Parse(entry.Version).ToString(2));
        Assert.All(minors, static minor => Assert.Equal(minor.MaxBy(static entry => Version.Parse(entry.Version)), Assert.Single(minor, static entry => entry.LatestMinor)));
    }
}
