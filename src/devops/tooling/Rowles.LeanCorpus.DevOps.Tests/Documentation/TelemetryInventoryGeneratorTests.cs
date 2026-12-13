using Rowles.LeanCorpus.DevOps.Documentation;

namespace Rowles.LeanCorpus.DevOps.Tests.Documentation;

public sealed class TelemetryInventoryGeneratorTests
{
    [Fact]
    public void StagesRegisteredRowsAndRejectsUnknownVersions()
    {
        var directory = Directory.CreateDirectory(RepositoryTemporaryStorage.NewPath("devops-tests", "telemetry-inventory-"));
        try
        {
            string config = Directory.CreateDirectory(Path.Combine(directory.FullName, ".config", "devops")).FullName;
            string docs = Directory.CreateDirectory(Path.Combine(directory.FullName, "observability")).FullName;
            string manifest = Path.Combine(config, "telemetry-contract.json");
            string spans = Path.Combine(docs, "09-activity-inventory.md");
            File.WriteAllText(Path.Combine(docs, "08-instrument-inventory.md"), "");
            File.WriteAllText(spans, "<!-- telemetry: Test -->");
            File.WriteAllText(manifest, """
                {"schemaVersion":1,"instruments":[],"activities":[{"section":"Test","name":"sample","tags":"id","recording":"once"}]}
                """);
            TelemetryInventoryGenerator.Generate(directory.FullName, directory.FullName);
            Assert.Equal("| `sample` | id | once |", File.ReadAllText(spans));
            File.WriteAllText(manifest, """
                {"schemaVersion":1,"instruments":[],"activities":[{"name":"same"},{"name":"same"}]}
                """);
            Assert.Throws<InvalidDataException>(() => TelemetryInventoryReader.Read(directory.FullName));
            File.WriteAllText(manifest, """{"schemaVersion":2}""");
            Assert.Throws<InvalidDataException>(() => TelemetryInventoryGenerator.Generate(directory.FullName, directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
