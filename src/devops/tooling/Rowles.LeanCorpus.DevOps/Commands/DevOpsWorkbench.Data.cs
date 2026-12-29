using Rowles.DataForge.Workloads;
using Spectre.Console;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class DevOpsWorkbench
{
    private void RunDataForge()
    {
        IReadOnlyList<string> arguments;
        string action = Select("DataForge", [
            "Back", "Preview release qualification", "Run release qualification", "Generate a dataset",
            "Reference dataset", "List profiles", "Inspect a generated dataset", "Verify a generated dataset",
            "Reproduce a generated dataset", "Enter token arguments"]);
        switch (action)
        {
            case "Preview release qualification":
                arguments = ["qualify", "--dry"];
                break;
            case "Run release qualification":
                arguments = ["qualify"];
                break;
            case "Generate a dataset":
                arguments = BuildDataForgeGenerationArguments();
                break;
            case "Reference dataset":
                arguments = BuildReferenceArguments();
                break;
            case "List profiles":
                arguments = ["profiles"];
                break;
            case "Inspect a generated dataset":
            case "Verify a generated dataset":
            case "Reproduce a generated dataset":
            {
                string path = ReadValue("Dataset directory or manifest path", "");
                if (path.Length == 0) return;
                string operation = action switch
                {
                    "Inspect a generated dataset" => "inspect",
                    "Verify a generated dataset" => "verify",
                    "Reproduce a generated dataset" => "reproduce",
                    _ => throw new ArgumentOutOfRangeException(nameof(action))
                };
                arguments = [operation, path];
                break;
            }
            case "Enter token arguments":
                arguments = ReadDataForgeArguments();
                break;
            default:
                return;
        }

        if (arguments.Count == 0)
            return;
        ExecuteWithConfirmation(["dataforge", .. arguments], "DataForge: " + string.Join(" ", arguments));
    }

    private IReadOnlyList<string> BuildDataForgeGenerationArguments()
    {
        string profile = Select("Synthetic profile", [
            "Back", "leancorpus-search", "leancorpus-vector", "leancorpus-hybrid",
            "leancorpus-stress", "rowles-text-multilingual", "leancorpus-e2e"]);
        if (profile == "Back")
            return [];
        string? mode = null;
        string? language = null;
        var arguments = new List<string> { "generate", "-Profile", profile };
        if (profile == "leancorpus-stress")
        {
            mode = Select("Stress workload mode", ["Back", .. DataForgeProfileOptions.StressModes]);
            if (mode == "Back")
                return [];
            arguments.AddRange(["-Mode", mode]);
        }
        else if (profile == "rowles-text-multilingual")
        {
            language = Select("Multilingual language", ["Back", .. DataForgeProfileOptions.MultilingualLanguages]);
            if (language == "Back")
                return [];
            arguments.AddRange(["-Language", language]);
        }

        AddOptionalPair(arguments, "-Version", ReadOptionalValue("Profile version override (blank for profile default)"));
        AddOptionalPair(arguments, "-Seed", ReadOptionalValue("Seed override (blank for profile default)"));
        AddOptionalPair(arguments, "-Count", ReadOptionalValue("Record count override (blank for profile default)"));

        if (profile == "leancorpus-vector" || mode == DataForgeProfileOptions.StressVectorMode)
        {
            AddOptionalPair(arguments, "-Dimension", ReadOptionalValue("Vector dimension override"));
            AddOptionalPair(arguments, "-VectorDistribution", ReadOptionalValue("Vector distribution override"));
            AddOptionalPair(arguments, "-ClusterCount", ReadOptionalValue("Vector cluster count override"));
            AddOptionalPair(arguments, "-QueryCount", ReadOptionalValue("Vector query count override"));
        }
        else if (profile == "leancorpus-hybrid" || mode == DataForgeProfileOptions.StressHybridMode)
        {
            AddOptionalPair(arguments, "-Dimension", ReadOptionalValue("Hybrid vector dimension override"));
            if (mode == DataForgeProfileOptions.StressHybridMode)
            {
                AddOptionalPair(arguments, "-CategoryCardinality", ReadOptionalValue("Category cardinality override"));
                AddOptionalPair(arguments, "-NarrowFilterBasisPoints", ReadOptionalValue("Narrow filter share override"));
            }
        }
        else if (mode == DataForgeProfileOptions.StressSearchMode)
        {
            AddOptionalPair(arguments, "-VeryLongShareBasisPoints", ReadOptionalValue("Very long record share override"));
            AddOptionalPair(arguments, "-LongShareBasisPoints", ReadOptionalValue("Long record share override"));
            AddOptionalPair(arguments, "-CategoryCardinality", ReadOptionalValue("Category cardinality override"));
            AddOptionalPair(arguments, "-RegionCardinality", ReadOptionalValue("Region cardinality override"));
            AddOptionalPair(arguments, "-RareAnchorBasisPoints", ReadOptionalValue("Rare anchor share override"));
        }

        if (mode is not null)
        {
            string largeWorkload = Select("Allow stress workloads above the safety limits?",
                ["Back", "No", "Yes, allow large"]);
            if (largeWorkload == "Back")
                return [];
            if (largeWorkload == "Yes, allow large")
                arguments.Add("-AllowLarge");
        }

        AddOptionalPair(arguments, "-Output", ReadOptionalValue("Output directory"));
        return arguments;
    }

    private IReadOnlyList<string> BuildReferenceArguments()
    {
        string action = Select("Wikipedia reference dataset", ["Back", "download", "build", "inspect", "verify"]);
        if (action == "Back")
            return [];
        var arguments = new List<string> { "reference", action };
        switch (action)
        {
            case "download":
                AddOptionalPair(arguments, "-Cache", ReadOptionalValue("Cache directory"));
                break;
            case "build":
                AddOptionalPair(arguments, "-Cache", ReadOptionalValue("Cache directory"));
                AddOptionalPair(arguments, "-Output", ReadOptionalValue("Output directory"));
                break;
            case "inspect":
            case "verify":
                AddOptionalPair(arguments, "-ReferencePath", ReadOptionalValue("Reference dataset path"));
                break;
        }
        return arguments;
    }

    private IReadOnlyList<string> ReadDataForgeArguments()
    {
        var arguments = new List<string>();
        while (arguments.Count < MaximumDataForgeArguments)
        {
            var argument = console.PromptAsync(
                new TextPrompt<string>($"Argument {arguments.Count + 1} (blank to finish)").AllowEmpty(),
                _promptCancellationToken).GetAwaiter().GetResult();
            if (argument.Length == 0)
            {
                break;
            }
            arguments.Add(argument);
        }
        return arguments;
    }

    private void FixturesAndCorpora()
    {
        switch (Select("Fixtures and corpora", ["Back", "List historical fixtures", "Generate historical fixtures", "Gutenberg corpus"]))
        {
            case "List historical fixtures":
            {
                var arguments = new List<string> { "fixtures", "list" };
                AddOptionalPair(arguments, "--version", ReadOptionalValue("Limit to version"));
                ExecuteWithConfirmation(arguments, "List historical fixtures");
                break;
            }
            case "Generate historical fixtures":
            {
                string version = ReadValue("Package version", "3.1.1");
                string scenario = Select("Fixture scenario", ["Back", "migration", "sparse-hnsw"]);
                if (scenario == "Back")
                    return;
                var arguments = new List<string> { "fixtures", "generate", "--version", version, "--scenario", scenario };
                AddOptionalPair(arguments, "--package-source", ReadOptionalValue("NuGet package source"));
                AddOptionalPair(arguments, "--output-dir", ReadOptionalValue("Output directory"));
                ExecuteWithConfirmation(arguments, $"Generate fixtures: {version}, {scenario}");
                break;
            }
            case "Gutenberg corpus":
            {
                string count = ReadValue("Book count", "200");
                var arguments = new List<string> { "corpus", "gutenberg", "--book-count", count };
                AddOptionalPair(arguments, "--output-dir", ReadOptionalValue("Output directory"));
                ExecuteWithConfirmation(arguments, $"Gutenberg corpus: {count} books");
                break;
            }
        }
    }
}
