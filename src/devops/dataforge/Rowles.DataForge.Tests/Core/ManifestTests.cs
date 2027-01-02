using System.Text;
using Rowles.DataForge;

namespace Rowles.DataForge.Tests.Core;

public sealed class ManifestTests
{
    private const string Hash = "0000000000000000000000000000000000000000000000000000000000000000";

    [Fact]
    public void Manifest_fields_and_parameter_order_are_canonical()
    {
        var manifest = CreateManifest(
            parameters: [new DataForgeParameter("zeta", "last"), new DataForgeParameter("alpha", "first")],
            dependencies: [new DataForgeDependencyVersion("z", "2"), new DataForgeDependencyVersion("a", "1")]) with
        {
            Summaries = [new DataForgeSummary("words", "3"), new DataForgeSummary("lines", "1")]
        };

        Assert.Equal(
            "{\"schemaVersion\":1,\"canonicalFormatVersion\":1,\"dataForgeVersion\":1,\"sourceKind\":\"Generated\"," +
            "\"profileId\":\"profile\",\"profileVersion\":1,\"seed\":42,\"recordCount\":1," +
            "\"parameters\":{\"alpha\":\"first\",\"zeta\":\"last\"}," +
            "\"dependencies\":[{\"name\":\"a\",\"version\":\"1\"},{\"name\":\"z\",\"version\":\"2\"}]," +
            $"\"logicalByteCount\":1,\"contentSha256\":\"{Hash}\",\"artefactSha256\":\"{Hash}\"," +
            "\"summaries\":[{\"name\":\"words\",\"value\":\"3\"},{\"name\":\"lines\",\"value\":\"1\"}],\"source\":null}\n",
            Encoding.UTF8.GetString(DataForgeManifestCodec.ToCanonicalBytes(manifest)));
    }

    [Fact]
    public void Canonical_manifest_round_trips_without_changing_bytes()
    {
        var path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("dataforge"), "dataforge-manifest-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var bytes = DataForgeManifestCodec.ToCanonicalBytes(CreateManifest());
            File.WriteAllBytes(path, bytes);
            var manifest = DataForgeManifestCodec.Read(path);
            Assert.Equivalent(CreateManifest(), manifest, strict: true);
            Assert.Equal(bytes, DataForgeManifestCodec.ToCanonicalBytes(manifest));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void Unsupported_versions_invalid_counts_missing_hashes_and_malformed_hashes_are_rejected()
    {
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { SchemaVersion = 2 }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { CanonicalFormatVersion = 2 }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { DataForgeVersion = 2 }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { RecordCount = 0 }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { RecordCount = 10_000_001 }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { ContentSha256 = string.Empty }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { ArtefactSha256 = new string('A', 64) }));
        foreach (string hash in new[] { string.Empty, new string('A', 64), new string('g', 64), new string('0', 63), new string('0', 65) })
        {
            Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { ContentSha256 = hash }));
            Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { ArtefactSha256 = hash }));
        }

        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { Seed = null }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { ProfileId = new string('é', 65) }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest(dependencies: [new DataForgeDependencyVersion("name", " ")])));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest(parameters: [new DataForgeParameter("key", new string('é', 513))])));

        const long largestRecord = 4_194_305;
        foreach (long bytes in new[] { 0, -1, 2 * largestRecord + 1 })
            Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(CreateManifest() with { RecordCount = 2, LogicalByteCount = bytes }));
        DataForgeManifestCodec.Validate(CreateManifest() with { RecordCount = 2, LogicalByteCount = 2 * largestRecord });
        DataForgeManifestCodec.Validate(CreateManifest() with { RecordCount = 10_000_000 });
    }

    [Fact]
    public void Duplicate_parameter_keys_are_rejected()
    {
        var manifest = CreateManifest(parameters:
        [
            new DataForgeParameter("repeat", "one"),
            new DataForgeParameter("repeat", "two")
        ]);
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(manifest));
    }

    [Fact]
    public void Duplicate_dependency_names_are_rejected()
    {
        var manifest = CreateManifest(dependencies:
        [
            new DataForgeDependencyVersion("Bogus", "35.6.5"),
            new DataForgeDependencyVersion("Bogus", "35.6.6")
        ]);

        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(manifest));
    }

    [Fact]
    public void Generated_manifests_reject_imported_source_metadata()
    {
        foreach (string[] names in new string[][] { [], ["datasetId"], ["datasetVersion"], ["datasetId", "datasetVersion"], ["other"] })
        {
            var manifest = CreateManifest() with { Source = names.ToDictionary(static name => name, static _ => "1", StringComparer.Ordinal) };
            var exception = Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(manifest));
            Assert.Contains("imported source metadata", exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Imported_manifests_reject_generated_fields_and_require_dataset_identity()
    {
        var imported = CreateImportedManifest();

        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(imported with { ProfileId = "profile" }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(imported with { ProfileVersion = 1 }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(imported with { Seed = 42 }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(imported with
        {
            Parameters = [new DataForgeParameter("unexpected", "value")]
        }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(imported with
        {
            Source = new Dictionary<string, string>(StringComparer.Ordinal) { ["datasetVersion"] = "1" }
        }));
        Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.Validate(imported with
        {
            Source = new Dictionary<string, string>(StringComparer.Ordinal) { ["datasetId"] = "dataset" }
        }));
    }

    [Fact]
    public void Strictly_validated_imported_manifest_round_trips_canonically()
    {
        var path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("dataforge"), "dataforge-imported-manifest-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var bytes = DataForgeManifestCodec.ToCanonicalBytes(CreateImportedManifest());
            File.WriteAllBytes(path, bytes);
            var manifest = DataForgeManifestCodec.Read(path);

            Assert.Equal(DataForgeSourceKind.Imported, manifest.SourceKind);
            Assert.Equivalent(CreateImportedManifest(), manifest, strict: true);
            Assert.Equal(bytes, DataForgeManifestCodec.ToCanonicalBytes(manifest));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void A_source_kind_that_does_not_exist_is_refused()
    {
        var manifest = CreateImportedManifest() with { SourceKind = (DataForgeSourceKind)7 };
        Assert.Contains("source kind 7", Assert.Throws<InvalidDataException>(() => DataForgeManifestCodec.ToCanonicalBytes(manifest)).Message);
    }

    [Fact]
    public void Generation_options_enforce_count_and_parameter_utf8_bounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataForgeGenerationOptions(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataForgeGenerationOptions(1, 10_000_001));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataForgeGenerationOptions(1, 1, new Dictionary<string, string> { [new string('k', 65)] = "v" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataForgeGenerationOptions(1, 1, new Dictionary<string, string> { ["key"] = new string('v', 1_025) }));
        // The limits count bytes: each é takes two.
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataForgeGenerationOptions(1, 1, new Dictionary<string, string> { [new string('é', 32) + "k"] = "v" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataForgeGenerationOptions(1, 1, new Dictionary<string, string> { ["key"] = new string('é', 512) + "v" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataForgeGenerationOptions(1, 1, new Dictionary<string, string> { [""] = "v" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataForgeGenerationOptions(1, 1, Enumerable.Range(0, 65).ToDictionary(static i => $"k{i}", static _ => "v")));
        var largest = Enumerable.Range(0, 63).ToDictionary(static i => $"k{i}", static _ => "v");
        largest[new string('é', 32)] = new string('é', 512);
        var options = new DataForgeGenerationOptions(1, 10_000_000, largest);
        Assert.Equal(largest.OrderBy(static pair => pair.Key, StringComparer.Ordinal), options.Parameters);
    }

    private static DataForgeManifest CreateManifest(
        IReadOnlyList<DataForgeParameter>? parameters = null,
        IReadOnlyList<DataForgeDependencyVersion>? dependencies = null) =>
        new(
            DataForgeVersions.ManifestSchemaVersion,
            DataForgeVersions.CanonicalFormatVersion,
            DataForgeVersions.DataForgeVersion,
            DataForgeSourceKind.Generated,
            "profile",
            1,
            42,
            1,
            parameters ?? [],
            dependencies ?? [],
            1,
            Hash,
            Hash,
            [],
            Source: null);

    private static DataForgeManifest CreateImportedManifest() => CreateManifest() with
    {
        SourceKind = DataForgeSourceKind.Imported,
        ProfileId = null,
        ProfileVersion = null,
        Seed = null,
        Parameters = [],
        Source = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["datasetId"] = "dataset",
            ["datasetVersion"] = "1"
        }
    };
}
