using Rowles.DataForge.Tool;

namespace Rowles.DataForge.Tests.Tool;

public sealed class CommandContractTests
{
    [Theory]
    [InlineData("--help")]
    [InlineData("help")]
    [InlineData("-h")]
    public void Help_requests_are_local_and_do_not_require_a_repository(string helpArgument)
    {
        string missingRepository = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-help-missing-");
        var output = new StringWriter();
        var error = new StringWriter();

        int exitCode = DataForgeCommandLine.Run([helpArgument], output, error, missingRepository);

        Assert.Equal(0, exitCode);
        Assert.Contains("profiles", output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("qualify", output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(error.ToString());
        Assert.False(Directory.Exists(missingRepository));
    }

    [Fact]
    public void Nested_reference_help_shows_the_matching_tool_options_without_running_it()
    {
        string missingRepository = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-help-missing-");
        var output = new StringWriter();
        var error = new StringWriter();

        int exitCode = DataForgeCommandLine.Run(["reference", "verify", "--help"], output, error, missingRepository);

        Assert.Equal(0, exitCode);
        Assert.Contains("reference verify [-Tier <20k|500k>] [-ReferencePath <path>]", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.ToString());
        Assert.False(Directory.Exists(missingRepository));
    }

    [Fact]
    public void Unsupported_nested_help_returns_actionable_usage_without_running_a_command()
    {
        string missingRepository = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-help-missing-");
        var output = new StringWriter();
        var error = new StringWriter();

        int exitCode = DataForgeCommandLine.Run(["reference", "unknown", "--help"], output, error, missingRepository);

        Assert.Equal(2, exitCode);
        Assert.Contains("Unknown DataForge reference help topic", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("help", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(missingRepository));
    }

    [Fact]
    public void Profiles_command_lists_identity_kind_defaults_and_description()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = DataForgeCommandLine.Run(["profiles"], output, error, RepositoryTemporaryStorage.GetAreaRoot("dataforge"));
        var text = output.ToString();

        Assert.Equal(0, exitCode);
        Assert.Contains("ID | Version | Kind | Default seed | Default count | Description", text, StringComparison.Ordinal);
        Assert.Contains("leancorpus-search | 1 | Generated | 42 | 20000", text, StringComparison.Ordinal);
        Assert.Contains("leancorpus-vector | 1 | Generated | 42 | 1000", text, StringComparison.Ordinal);
        Assert.Contains("leancorpus-hybrid | 1 | Generated | 42 | 20000", text, StringComparison.Ordinal);
        Assert.Contains("leancorpus-stress | 1 | Generated | 42 | 100000", text, StringComparison.Ordinal);
        Assert.Contains("rowles-text-multilingual | 1 | Generated | 42 | 256", text, StringComparison.Ordinal);
        Assert.Contains("leancorpus-e2e | 1 | Generated | 42 | 256", text, StringComparison.Ordinal);
        Assert.Empty(error.ToString());
        string[][] rows = [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1).Select(static line => line.Split(" | "))];
        Assert.All(rows, static row => Assert.True(row.Length == 6 && row[5].Length > 10));
        Assert.Equal(rows.Length, rows.Select(static row => row[5]).Distinct().Count());
        Assert.Equal(rows.Select(static row => row[0]).Order(StringComparer.Ordinal), rows.Select(static row => row[0]));
    }

    [Fact]
    public void Profiles_json_command_exposes_the_registered_descriptors()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = DataForgeCommandLine.Run(["profiles", "-Json"], output, error, RepositoryTemporaryStorage.GetAreaRoot("dataforge"));
        using var document = System.Text.Json.JsonDocument.Parse(output.ToString());
        var profiles = document.RootElement.EnumerateArray().ToArray();

        Assert.Equal(0, exitCode);
        Assert.Contains(profiles, profile => profile.GetProperty("profileId").GetString() == "leancorpus-search" &&
            profile.GetProperty("profileVersion").GetInt32() == 1 &&
            profile.GetProperty("defaultSeed").GetUInt64() == 42 &&
            profile.GetProperty("defaultCount").GetInt32() == 20000 &&
            profile.GetProperty("description").GetString() is not null);
        Assert.Empty(error.ToString());
        // The same profiles as in the table, with the same values.
        var table = Run(RepositoryTemporaryStorage.GetAreaRoot("dataforge"), "profiles");
        Assert.Equal(
            table.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1).Select(static line => line.Split(" | ")).Select(static row => (row[0], row[1], row[3], row[4], row[5])),
            profiles.Select(static profile => (profile.GetProperty("profileId").GetString()!, profile.GetProperty("profileVersion").GetRawText(),
                profile.GetProperty("defaultSeed").GetRawText(), profile.GetProperty("defaultCount").GetRawText(), profile.GetProperty("description").GetString()!)));
    }

    [Fact]
    public void Vector_profile_parameters_round_trip_through_manifest_and_reproduction()
    {
        var root = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-vector-cli-");
        var outputPath = Path.Combine(root, "vector");
        try
        {
            var generated = Run(root, "generate", "-Profile", "leancorpus-vector", "-Version", "1",
                "-Seed", "42", "-Count", "16", "-Dimension", "64",
                "-VectorDistribution", "Clustered", "-ClusterCount", "4", "-QueryCount", "2",
                "-Output", outputPath);
            Assert.Equal(0, generated.ExitCode);
            var inspected = Run(root, "inspect", outputPath);
            Assert.Equal(0, inspected.ExitCode);
            Assert.Contains("Parameter.dimension: 64", inspected.Output, StringComparison.Ordinal);
            Assert.Contains("Parameter.vectorDistribution: Clustered", inspected.Output, StringComparison.Ordinal);
            Assert.Contains("Parameter.clusterCount: 4", inspected.Output, StringComparison.Ordinal);
            Assert.Contains("Parameter.queryCount: 2", inspected.Output, StringComparison.Ordinal);
            Assert.Equal(0, Run(root, "verify", outputPath).ExitCode);
            Assert.Equal(0, Run(root, "reproduce", outputPath).ExitCode);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static System.Text.Json.JsonElement[] ReadRecords(string directory, int expectedCount)
    {
        var records = File.ReadAllLines(Path.Combine(directory, "records.ndjson"))
            .Select(static line => System.Text.Json.JsonDocument.Parse(line).RootElement).ToArray();
        Assert.Equal(expectedCount, records.Length);
        return records;
    }

    [Fact]
    public void Hybrid_profile_round_trips_through_manifest_and_reproduction()
    {
        var root = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-hybrid-cli-");
        var outputPath = Path.Combine(root, "hybrid");
        try
        {
            var generated = Run(root, "generate", "-Profile", "leancorpus-hybrid", "-Version", "1",
                "-Seed", "42", "-Count", "16", "-Dimension", "32", "-Output", outputPath);
            Assert.Equal(0, generated.ExitCode);
            Assert.All(ReadRecords(outputPath, 16), static record =>
                Assert.Equal(32 * sizeof(float), record.GetProperty("vectorBitsBase64").GetBytesFromBase64().Length));
            Assert.Contains("Parameter.dimension: 32", Run(root, "inspect", outputPath).Output, StringComparison.Ordinal);
            Assert.Equal(0, Run(root, "verify", outputPath).ExitCode);
            Assert.Equal(0, Run(root, "reproduce", outputPath).ExitCode);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("search")]
    [InlineData("vector")]
    [InlineData("hybrid")]
    public void Stress_modes_round_trip_with_replay_identity(string mode)
    {
        var root = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-stress-cli-");
        var outputPath = Path.Combine(root, mode);
        try
        {
            var generated = Run(root, "generate", "-Profile", "leancorpus-stress", "-Mode", mode,
                "-Count", "12", "-Output", outputPath);
            Assert.Equal(0, generated.ExitCode);
            Assert.All(ReadRecords(outputPath, 12), record =>
            {
                Assert.Equal(mode is "search" or "hybrid", record.TryGetProperty("body", out _));
                Assert.Equal(mode is "vector" or "hybrid", record.TryGetProperty("vectorBitsBase64", out _));
            });
            var inspected = Run(root, "inspect", outputPath);
            Assert.Contains("Parameter.mode: " + mode, inspected.Output, StringComparison.Ordinal);
            Assert.Equal(0, Run(root, "verify", outputPath).ExitCode);
            Assert.Equal(0, Run(root, "reproduce", outputPath).ExitCode);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Search_stress_limit_requires_allow_large_and_reports_replay_identity()
    {
        var blocked = Run(RepositoryTemporaryStorage.GetAreaRoot("dataforge"), "generate", "-Profile", "leancorpus-stress",
            "-Mode", "search", "-Count", "1000001", "-CategoryCardinality", "1024");
        Assert.Equal(2, blocked.ExitCode);
        Assert.Contains("leancorpus-stress/v1 seed=42 count=1000001 parameters=[categoryCardinality=1024,mode=search]",
            blocked.Error, StringComparison.Ordinal);
        Assert.Contains("-AllowLarge", blocked.Error, StringComparison.Ordinal);

        // With the flag the next check has its turn, and that one stops this command.
        var allowed = Run(RepositoryTemporaryStorage.GetAreaRoot("dataforge"), "generate", "-Profile", "leancorpus-stress",
            "-Mode", "search", "-Count", "1000001", "-CategoryCardinality", "100001", "-AllowLarge");
        Assert.NotEqual(0, allowed.ExitCode);
        Assert.DoesNotContain("requires -AllowLarge", allowed.Error, StringComparison.Ordinal);
        Assert.Contains("categoryCardinality must be between 1 and 100000", allowed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_stress_parameters_report_complete_replay_identity()
    {
        var invalid = Run(RepositoryTemporaryStorage.GetAreaRoot("dataforge"), "generate", "-Profile", "leancorpus-stress",
            "-Mode", "hybrid", "-Count", "12", "-RegionCardinality", "256");
        Assert.Equal(2, invalid.ExitCode);
        Assert.Contains("leancorpus-stress/v1 seed=42 count=12 parameters=[mode=hybrid,regionCardinality=256]",
            invalid.Error, StringComparison.Ordinal);
        Assert.Contains("Unknown hybrid stress parameter", invalid.Error, StringComparison.Ordinal);

        var outside = Run(RepositoryTemporaryStorage.GetAreaRoot("dataforge"), "generate", "-Profile", "leancorpus-stress",
            "-Mode", "hybrid", "-Count", "12", "-CategoryCardinality", "100001");
        Assert.NotEqual(0, outside.ExitCode);
        Assert.Contains("leancorpus-stress/v1 seed=42 count=12 parameters=[categoryCardinality=100001,mode=hybrid]", outside.Error, StringComparison.Ordinal);
        Assert.Contains("categoryCardinality must be between 1 and 100000", outside.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Multilingual_languages_round_trip_through_manifest_and_reproduction()
    {
        var root = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-text-cli-");
        try
        {
            Assert.Contains("en", Rowles.DataForge.Workloads.RowlesTextMultilingualProfile.Languages);
            Assert.True(Rowles.DataForge.Workloads.RowlesTextMultilingualProfile.Languages.Count > 10);
            foreach (var language in Rowles.DataForge.Workloads.RowlesTextMultilingualProfile.Languages)
            {
                var path = Path.Combine(root, language);
                var generated = Run(root, "generate", "-Profile", "rowles-text-multilingual",
                    "-Language", language, "-Count", "16", "-Output", path);
                Assert.Equal(0, generated.ExitCode);
                Assert.Contains("Parameter.language: " + language, Run(root, "inspect", path).Output, StringComparison.Ordinal);
                Assert.Equal(0, Run(root, "verify", path).ExitCode);
                Assert.Equal(0, Run(root, "reproduce", path).ExitCode);
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void E2e_profile_round_trips_at_default_count()
    {
        var root = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-e2e-cli-");
        var path = Path.Combine(root, "e2e");
        try
        {
            var generated = Run(root, "generate", "-Profile", "leancorpus-e2e", "-Output", path);
            Assert.Equal(0, generated.ExitCode);
            Assert.Contains("Count: 256", generated.Output, StringComparison.Ordinal);
            Assert.Equal(0, Run(root, "verify", path).ExitCode);
            Assert.Equal(0, Run(root, "reproduce", path).ExitCode);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Generate_inspect_verify_and_reproduce_commands_work_together()
    {
        var root = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-cli-");
        var outputPath = Path.Combine(root, "generated", "sample");
        try
        {
            var generated = Run(root, "generate", "-Profile", "leancorpus-search", "-Version", "1", "-Seed", "42", "-Count", "12", "-Output", outputPath);
            Assert.Equal(0, generated.ExitCode);
            Assert.Contains("Profile: leancorpus-search", generated.Output, StringComparison.Ordinal);
            Assert.Contains("ContentSha256:", generated.Output, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(outputPath, "manifest.json")));

            var inspected = Run(root, "inspect", outputPath);
            Assert.Equal(0, inspected.ExitCode);
            Assert.Contains("Count: 12", inspected.Output, StringComparison.Ordinal);

            var verified = Run(root, "verify", outputPath);
            Assert.Equal(0, verified.ExitCode);
            Assert.Contains("Verified: true", verified.Output, StringComparison.Ordinal);

            var reproduced = Run(root, "reproduce", outputPath);
            Assert.Equal(0, reproduced.ExitCode);
            Assert.Contains("Reproduced: true", reproduced.Output, StringComparison.Ordinal);

            var refusedOverwrite = Run(root, "generate", "-Profile", "leancorpus-search", "-Version", "1", "-Seed", "42", "-Count", "12", "-Output", outputPath);
            Assert.Equal(1, refusedOverwrite.ExitCode);

            var forced = Run(root, "generate", "-Profile", "leancorpus-search", "-Version", "1", "-Seed", "42", "-Count", "12", "-Output", outputPath, "-Force");
            Assert.Equal(0, forced.ExitCode);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Invalid_commands_and_output_path_traversal_return_exit_code_two()
    {
        var root = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-cli-path-");
        Directory.CreateDirectory(root);
        try
        {
            var unknown = Run(root, "unknown");
            Assert.Equal(2, unknown.ExitCode);
            Assert.Contains("Unknown DataForge command", unknown.Error, StringComparison.Ordinal);

            Assert.Contains("Help does not accept trailing arguments.", Run(root, "help", "generate", "-h", "extra").Error);
            Assert.Contains("Help options do not accept trailing arguments.", Run(root, "generate", "-h", "extra").Error);
            Assert.Contains("Help accepts a command name", Run(root, "help", "profiles", "extra").Error);
            Assert.Contains("Unknown DataForge help topic", Run(root, "help", "qualify").Error);
            Assert.Contains("help does not accept command options", Run(root, "generate", "-Force", "-h").Error);
            Assert.Equal(0, Run(root, "help", "profiles", "-h", "--", "extra").ExitCode);

            Assert.Contains("-AllowLarge is available only", Run(root, "generate", "-Profile", "leancorpus-search", "-AllowLarge").Error);
            Assert.Contains("-Mode is available only", Run(root, "generate", "-Profile", "leancorpus-search", "-Mode", "search").Error);
            Assert.Contains("-Language is available only", Run(root, "generate", "-Profile", "leancorpus-search", "-Language", "en").Error);
            Assert.Contains("Profile parameters are not accepted", Run(root, "generate", "-Profile", "leancorpus-search", "-Dimension", "64").Error);
            Assert.Contains("accepts only the language", Run(root, "generate", "-Profile", "rowles-text-multilingual", "-Language", "en", "-Dimension", "64").Error);
            Assert.Contains("accepts only the dimension", Run(root, "generate", "-Profile", "leancorpus-hybrid", "-QueryCount", "2").Error);
            Assert.Contains("accepts only vector parameters", Run(root, "generate", "-Profile", "leancorpus-vector", "-RegionCardinality", "2").Error);

            var outsideName = Path.GetFileName(root) + "-outside";
            var traversal = Run(root, "generate", "-Profile", "leancorpus-search", "-Version", "1", "-Seed", "42", "-Count", "3", "-Output", "../" + outsideName);
            Assert.Equal(2, traversal.ExitCode);
            Assert.Contains("parent-directory traversal", traversal.Error, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(root)!, outsideName)));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static (int ExitCode, string Output, string Error) Run(string root, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = DataForgeCommandLine.Run(args, output, error, root);
        return (exitCode, output.ToString(), error.ToString());
    }
}
