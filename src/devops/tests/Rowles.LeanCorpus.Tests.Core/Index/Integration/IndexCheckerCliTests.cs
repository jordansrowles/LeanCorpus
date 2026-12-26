using Rowles.LeanCorpus.Index.Inspection;
using Rowles.LeanCorpus.Cli.TestLab;
using Rowles.LeanCorpus.Cli.Rendering;
using Rowles.LeanCorpus.Cli.Creation;
using System.Text.Json;
using Rowles.LeanCorpus.Cli;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexCheckerCliTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public IndexCheckerCliTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "IndexCheckerCli: Check Valid Index Returns Zero")]
    public void IndexCheckerCli_CheckValidIndex_ReturnsZero()
    {
        var path = CreateIndex("cli_valid");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["check", path], output, error);

        Assert.Equal(0, exitCode);
        Assert.Contains("Healthy", output.ToString());
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Check Corrupt Index Returns One")]
    public void IndexCheckerCli_CheckCorruptIndex_ReturnsOne()
    {
        var path = CreateIndex("cli_corrupt");
        File.Delete(Directory.GetFiles(path, "*.dic").Single());
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["check", path], output, error);

        Assert.Equal(1, exitCode);
        Assert.Contains(IndexCheckIssueCodes.RequiredFileMissing, output.ToString());
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Json Writes Stable Shape")]
    public void IndexCheckerCli_CheckJson_WritesStableJson()
    {
        var path = CreateIndex("cli_json");
        File.Delete(Directory.GetFiles(path, "*.dic").Single());
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["check", path, "--json"], output, error);

        Assert.Equal(1, exitCode);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.False(result.RootElement.GetProperty("isHealthy").GetBoolean());
        var missing = Assert.Single(result.RootElement.GetProperty("issues").EnumerateArray(),
            static issue => issue.GetProperty("code").GetString() == IndexCheckIssueCodes.RequiredFileMissing);
        Assert.Equal("seg_0.dic", missing.GetProperty("fileName").GetString());
        Assert.NotEmpty(missing.GetProperty("suggestedActions").EnumerateArray());
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Invalid Arguments Return Two")]
    public void IndexCheckerCli_InvalidArguments_ReturnsTwo()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["check", "--unknown"], output, error);

        Assert.Equal(2, exitCode);
        Assert.NotEqual(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Output Writes Report File")]
    public void IndexCheckerCli_Output_WritesReportFile()
    {
        var path = CreateIndex("cli_output");
        var outputPath = Path.Combine(_fixture.Path, "cli-output-report.txt");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["check", path, "--output", outputPath, "--summary-only"], output, error);

        Assert.Equal(0, exitCode);
        Assert.Contains("Wrote check result", output.ToString());
        Assert.Contains("Healthy", File.ReadAllText(outputPath));
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Inspect Json Writes Inventory")]
    public void IndexCheckerCli_InspectJson_WritesInventory()
    {
        var path = CreateIndex("cli_inspect");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["inspect", path, "--json"], output, error);

        Assert.Equal(0, exitCode);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(1, result.RootElement.GetProperty("commitGeneration").GetInt32());
        var segment = Assert.Single(result.RootElement.GetProperty("segments").EnumerateArray());
        Assert.Equal(("seg_0", 1), (segment.GetProperty("segmentId").GetString(), segment.GetProperty("docCount").GetInt32()));
        Assert.Contains("seg_0.pos", segment.GetProperty("files").EnumerateArray().Select(static file => file.GetProperty("fileName").GetString()));
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Compat Valid Index Returns Zero")]
    public void IndexCheckerCli_CompatValidIndex_ReturnsZero()
    {
        var path = CreateIndex("cli_compat");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["compat", path], output, error);

        Assert.Equal(0, exitCode);
        Assert.Contains("Status: Compatible", output.ToString());
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Compat Json Writes Safety Flags")]
    public void IndexCheckerCli_CompatJson_WritesSafetyFlags()
    {
        var path = CreateIndex("cli_compat_json");
        WriteCodecVersion(path, "*.dic", CodecConstants.TermDictionaryVersion + 1);
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["compat", path, "--json"], output, error);

        Assert.Equal(1, exitCode);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(nameof(IndexCompatibilityStatus.UnsupportedFutureFormat), result.RootElement.GetProperty("status").GetString());
        Assert.False(result.RootElement.GetProperty("canRead").GetBoolean());
        Assert.False(result.RootElement.GetProperty("canWrite").GetBoolean());
        Assert.False(result.RootElement.GetProperty("canValidate").GetBoolean());
        Assert.False(result.RootElement.GetProperty("canMigrate").GetBoolean());
        Assert.True(result.RootElement.GetProperty("mustReject").GetBoolean());
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Migrate Dry Run Returns Plan")]
    public void IndexCheckerCli_MigrateDryRun_ReturnsPlan()
    {
        var path = Path.Combine(_fixture.Path, "cli_migrate");
        IndexCreator.CreatePreset("codec-migration-required", path, 42, null, 32, "Clustered", "en");
        string before = IndexFingerprinter.Calculate(path).PhysicalFingerprint;
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["migrate", path, "--dry-run"], output, error);

        Assert.Equal(0, exitCode);
        string text = output.ToString();
        Assert.StartsWith("Migration dry-run", text, StringComparison.Ordinal);
        Assert.Contains("Rewrite seg_0.dvs Rewrite seg_0.dvs from Sorted DocValues v2 to v3.", text, StringComparison.Ordinal);
        Assert.Equal(before, IndexFingerprinter.Calculate(path).PhysicalFingerprint);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Migrate Dry Run Overrides Execute")]
    public void IndexCheckerCli_MigrateDryRun_OverridesExecute()
    {
        var path = Path.Combine(_fixture.Path, "cli_migrate_dry_run_wins");
        IndexCreator.CreatePreset("codec-migration-required", path, 42, null, 32, "Clustered", "en");
        string before = IndexFingerprinter.Calculate(path).PhysicalFingerprint;
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["migrate", path, "--execute", "--dry-run"], output, error);

        Assert.Equal(0, exitCode);
        string text = output.ToString();
        Assert.StartsWith("Migration dry-run", text, StringComparison.Ordinal);
        Assert.Contains("Rewrite seg_0.dvs Rewrite seg_0.dvs from Sorted DocValues v2 to v3.", text, StringComparison.Ordinal);
        Assert.Equal(before, IndexFingerprinter.Calculate(path).PhysicalFingerprint);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Migrate Execute Runs Migration")]
    public void IndexCheckerCli_MigrateExecute_RunsMigration()
    {
        var path = Path.Combine(_fixture.Path, "cli_migrate_execute");
        IndexCreator.CreatePreset("codec-migration-required", path, 42, null, 32, "Clustered", "en");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["migrate", path, "--execute"], output, error);

        Assert.Equal(0, exitCode);
        Assert.StartsWith($"Migration{Environment.NewLine}Succeeded: True{Environment.NewLine}", output.ToString(), StringComparison.Ordinal);
        using var directory = new MMapDirectory(path);
        Assert.Empty(IndexCompatibility.Check(directory, new IndexCompatibilityOptions()).MigrationActions);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(6, searcher.Count(new MatchAllDocsQuery()));
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Backup Writes Manifest")]
    public void IndexCheckerCli_Backup_WritesManifest()
    {
        var path = CreateIndex("cli_backup");
        var backupPath = Path.Combine(_fixture.Path, "cli-backup-output");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["backup", path, backupPath], output, error);

        Assert.Equal(0, exitCode);
        Assert.Contains("Backup", output.ToString());
        Assert.True(File.Exists(Path.Combine(backupPath, "leancorpus-backup-manifest.json")));
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Backup Json Writes Manifest Shape")]
    public void IndexCheckerCli_BackupJson_WritesManifestShape()
    {
        var path = CreateIndex("cli_backup_json");
        var backupPath = Path.Combine(_fixture.Path, "cli-backup-json-output");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["backup", path, backupPath, "--json"], output, error);

        Assert.Equal(0, exitCode);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(1, result.RootElement.GetProperty("commitGeneration").GetInt32());
        var files = result.RootElement.GetProperty("files").EnumerateArray().ToArray();
        Assert.Contains("segments_1", files.Select(static file => file.GetProperty("fileName").GetString()));
        Assert.Contains("seg_0.pos", files.Select(static file => file.GetProperty("fileName").GetString()));
        Assert.All(files, file => Assert.Equal(
            new FileInfo(Path.Combine(backupPath, file.GetProperty("fileName").GetString()!)).Length, file.GetProperty("length").GetInt64()));
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Restore Recreates Healthy Index")]
    public void IndexCheckerCli_Restore_RecreatesHealthyIndex()
    {
        var path = CreateIndex("cli_restore");
        var backupPath = Path.Combine(_fixture.Path, "cli-restore-backup");
        var restorePath = Path.Combine(_fixture.Path, "cli-restore-output");
        using var backupOutput = new StringWriter();
        using var backupError = new StringWriter();
        using var restoreOutput = new StringWriter();
        using var restoreError = new StringWriter();

        int backupExitCode = IndexCheckerCli.Run(["backup", path, backupPath], backupOutput, backupError);
        int restoreExitCode = IndexCheckerCli.Run(["restore", backupPath, restorePath, "--json"], restoreOutput, restoreError);

        Assert.Equal(0, backupExitCode);
        Assert.Equal(0, restoreExitCode);
        using var result = JsonDocument.Parse(restoreOutput.ToString());
        Assert.True(result.RootElement.GetProperty("isHealthy").GetBoolean());
        Assert.True(File.Exists(Path.Combine(restorePath, "segments_1")));
        Assert.Equal(IndexFingerprinter.Calculate(path).LogicalFingerprint, IndexFingerprinter.Calculate(restorePath).LogicalFingerprint);
        using var searcher = new IndexSearcher(new MMapDirectory(restorePath));
        Assert.Equal(1, searcher.Count(new TermQuery("body", "hello")));
        Assert.Equal(string.Empty, restoreError.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Restore of a damaged index returns one and keeps the target")]
    public void IndexCheckerCli_RestoreDamagedIndex_ReturnsOneAndKeepsTheTarget()
    {
        string backupPath = Path.Combine(_fixture.Path, "cli-restore-damaged-backup");
        string targetPath = CreateIndex("cli_restore_damaged_target");
        string[] before = [.. Directory.GetFiles(targetPath).Order()];
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, IndexCheckerCli.Run(["backup", CreateIndex("cli_restore_damaged"), backupPath], output, error));
        string manifestPath = Path.Combine(backupPath, Rowles.LeanCorpus.Index.Backup.IndexBackup.ManifestFileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!;
        var files = manifest["Files"]!.AsArray();
        files.Remove(files.First(static file => ((string)file!["FileName"]!).EndsWith(".dic", StringComparison.Ordinal)));
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        int exitCode = IndexCheckerCli.Run(["restore", backupPath, targetPath, "--overwrite"], output, error);

        Assert.Equal(1, exitCode);
        Assert.Contains("the target was not changed", error.ToString(), StringComparison.Ordinal);
        Assert.Contains(".dic", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Directory.GetFiles(targetPath).Order());
    }

    [Fact(DisplayName = "IndexCheckerCli: Restore Corrupt Backup Returns Two")]
    public void IndexCheckerCli_RestoreCorruptBackup_ReturnsTwo()
    {
        var path = CreateIndex("cli_restore_corrupt");
        var backupPath = Path.Combine(_fixture.Path, "cli-restore-corrupt-backup");
        var restorePath = Path.Combine(_fixture.Path, "cli-restore-corrupt-output");
        using var backupOutput = new StringWriter();
        using var backupError = new StringWriter();
        using var restoreOutput = new StringWriter();
        using var restoreError = new StringWriter();

        int backupExitCode = IndexCheckerCli.Run(["backup", path, backupPath], backupOutput, backupError);
        File.AppendAllText(Directory.GetFiles(backupPath, "*.dic").Single(), "corruption");
        int restoreExitCode = IndexCheckerCli.Run(["restore", backupPath, restorePath], restoreOutput, restoreError);

        Assert.Equal(0, backupExitCode);
        Assert.Equal(2, restoreExitCode);
        Assert.NotEqual(string.Empty, restoreError.ToString());
    }

    private string CreateIndex(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        var dir = new MMapDirectory(path);
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello world"));
        writer.AddDocument(doc);
        writer.Commit();
        return path;
    }

    private static void WriteCodecVersion(string indexPath, string pattern, int version)
    {
        OldIndexFormat.RemoveFileRecords(indexPath);
        var path = Directory.GetFiles(indexPath, pattern).Single();
        using var stream = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.Position = 6;
        stream.Write(BitConverter.GetBytes(version));
    }
}
