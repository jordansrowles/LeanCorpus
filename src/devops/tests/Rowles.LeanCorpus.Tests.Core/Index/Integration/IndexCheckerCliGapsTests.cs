using Rowles.LeanCorpus.Tests.Core.Fixtures;
using System.Text.Json;
using Rowles.LeanCorpus.Cli;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Covers branches and lines in <see cref="IndexCheckerCli"/> not reached by
/// <see cref="IndexCheckerCliTests"/>: null-arg overload, RunCheck catch block,
/// CreateRequest guard, OpenDirectory guard, WriteCliResult output-file branch,
/// WriteOutputFile JSON branch, WriteInspectText, WriteCompatibilityText actions,
/// WriteMigrationText actions, WriteRestoreText, WriteJson migration switch arm,
/// ShouldFail failOnWarnings branch, CliMigrationActionDto.FromAction,
/// and CliRestoreResultDto.FromResult null ValidationResult branch.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexCheckerCliGapsTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public IndexCheckerCliGapsTests(TestDirectoryFixture fixture) => _fixture = fixture;

    #region No arguments

    [Fact(DisplayName = "IndexCheckerCli: Run(null) throws ArgumentNullException")]
    public void Run_NullArgs_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => IndexCheckerCli.Run(null!));
    }

    #endregion

    #region A path that is no directory

    [Fact(DisplayName = "IndexCheckerCli: RunCheck with file path returns InvalidArguments")]
    public void RunCheck_FilePath_ReturnsInvalidArguments()
    {
        var filePath = Path.Combine(_fixture.Path, "not_a_directory.txt");
        File.WriteAllText(filePath, "not an index directory");
        var request = new CheckRequest(
            filePath,
            new IndexCheckOptions(),
            Json: false,
            SummaryOnly: false,
            FailOnWarnings: false,
            OutputPath: null);

        using var output = new StringWriter();
        using var error  = new StringWriter();
        int code = IndexCheckerCli.RunCheck(request, output, error);

        Assert.Equal(CliExitCodes.InvalidArguments, code);
        Assert.NotEmpty(error.ToString());
    }

    #endregion

    #region CreateRequest guards

    [Fact(DisplayName = "IndexCheckerCli: CreateRequest with empty path throws ArgumentException")]
    public void CreateRequest_EmptyPath_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            IndexCheckerCli.CreateRequest("", false, false, false, false, false, false, false, false, false, false, null));
    }

    [Fact(DisplayName = "IndexCheckerCli: CreateRequest with non-existent path throws ArgumentException")]
    public void CreateRequest_NonExistentPath_Throws()
    {
        var nonExistent = Path.Combine(_fixture.Path, "no_such_dir_" + Guid.NewGuid().ToString("N"));
        Assert.Throws<ArgumentException>(() =>
            IndexCheckerCli.CreateRequest(nonExistent, false, false, false, false, false, false, false, false, false, false, null));
    }

    #endregion

    #region OpenDirectory guards

    [Fact(DisplayName = "IndexCheckerCli: Inspect empty path returns InvalidArguments")]
    public void Inspect_EmptyPath_ReturnsInvalidArguments()
    {
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["inspect", ""], output, error);

        Assert.Equal(CliExitCodes.InvalidArguments, code);
        Assert.NotEmpty(error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Inspect non-existent path returns InvalidArguments")]
    public void Inspect_NonExistentPath_ReturnsInvalidArguments()
    {
        var nonExistent = Path.Combine(_fixture.Path, "no_such_dir_" + Guid.NewGuid().ToString("N"));
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["inspect", nonExistent], output, error);

        Assert.Equal(CliExitCodes.InvalidArguments, code);
        Assert.NotEmpty(error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Compat non-existent path returns InvalidArguments")]
    public void Compat_NonExistentPath_ReturnsInvalidArguments()
    {
        var nonExistent = Path.Combine(_fixture.Path, "no_such_dir_" + Guid.NewGuid().ToString("N"));
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["compat", nonExistent], output, error);

        Assert.Equal(CliExitCodes.InvalidArguments, code);
        Assert.NotEmpty(error.ToString());
    }

    [Fact(DisplayName = "IndexCheckerCli: Migrate non-existent path returns InvalidArguments")]
    public void Migrate_NonExistentPath_ReturnsInvalidArguments()
    {
        var nonExistent = Path.Combine(_fixture.Path, "no_such_dir_" + Guid.NewGuid().ToString("N"));
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["migrate", nonExistent, "--dry-run"], output, error);

        Assert.Equal(CliExitCodes.InvalidArguments, code);
        Assert.NotEmpty(error.ToString());
    }

    #endregion

    #region WriteInspectText

    [Fact(DisplayName = "IndexCheckerCli: Inspect text mode writes segment inventory")]
    public void Inspect_TextOutput_WritesSegmentInventory()
    {
        var path = CreateIndex("cli_gaps_inspect_text");
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["inspect", path], output, error);

        Assert.Equal(0, code);
        AssertInventory(path, output.ToString());
        Assert.Empty(error.ToString());
    }

    #endregion

    #region WriteCliResult output-file branch

    [Fact(DisplayName = "IndexCheckerCli: Inspect with output file writes file and confirms")]
    public void Inspect_WithOutputFile_WritesFileAndPrintsConfirmation()
    {
        var path = CreateIndex("cli_gaps_inspect_output");
        var outPath = Path.Combine(_fixture.Path, "inspect-output.txt");
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["inspect", path, "--output", outPath], output, error);

        Assert.Equal(0, code);
        Assert.Contains("Wrote result to", output.ToString());
        Assert.True(File.Exists(outPath));
        AssertInventory(path, File.ReadAllText(outPath));
        Assert.Empty(error.ToString());
    }

    #endregion

    #region WriteOutputFile JSON branch

    [Fact(DisplayName = "IndexCheckerCli: Check with output file and JSON writes JSON to file")]
    public void Check_WithOutputFileAndJson_WritesJsonToFile()
    {
        var path    = CreateIndex("cli_gaps_check_json_output");
        var outPath = Path.Combine(_fixture.Path, "check-output.json");
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["check", path, "--output", outPath, "--json"], output, error);

        Assert.Equal(0, code);
        Assert.True(File.Exists(outPath));
        using var result = JsonDocument.Parse(File.ReadAllText(outPath));
        Assert.True(result.RootElement.GetProperty("isHealthy").GetBoolean());
        Assert.Equal(1, result.RootElement.GetProperty("segmentsChecked").GetInt32());
        Assert.Equal(1, result.RootElement.GetProperty("documentsChecked").GetInt32());
        Assert.Empty(result.RootElement.GetProperty("issues").EnumerateArray());
        Assert.Empty(error.ToString());
    }

    #endregion

    #region WriteCompatibilityText migration actions loop

    [Fact(DisplayName = "IndexCheckerCli: Compat older readable index text output writes migration actions")]
    public void Compat_OlderReadableIndex_TextOutput_WritesMigrationActions()
    {
        var path = CreateIndex("cli_gaps_compat_actions");
        WriteCodecVersion(path, "*.nrm", CodecConstants.NormsVersion - 1);
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["compat", path], output, error);

        Assert.Equal(0, code);
        var text = output.ToString();
        Assert.Contains("Status: MigrationRecommended", text);
        using var directory = new MMapDirectory(path);
        AssertActions(IndexCompatibility.Check(directory, new IndexCompatibilityOptions()).MigrationActions, text);
        Assert.Empty(error.ToString());
    }

    #endregion

    #region WriteMigrationText actions loop

    [Fact(DisplayName = "IndexCheckerCli: Migrate dry-run older readable index text output writes actions")]
    public void Migrate_DryRun_OlderReadableIndex_TextOutput_WritesActions()
    {
        var path = CreateIndex("cli_gaps_migrate_actions");
        WriteCodecVersion(path, "*.nrm", CodecConstants.NormsVersion - 1);
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["migrate", path, "--dry-run"], output, error);

        Assert.Equal(0, code);
        var text = output.ToString();
        Assert.Contains("Migration dry-run", text);
        Assert.Contains("Succeeded: True", text);
        using var directory = new MMapDirectory(path);
        AssertActions(IndexCodecMigrator.Plan(directory, new IndexCodecMigrationOptions { DryRun = true }).Actions, text);
        Assert.Empty(error.ToString());
    }

    #endregion

    #region WriteJson migration switch arm

    [Fact(DisplayName = "IndexCheckerCli: Migrate dry-run JSON output writes migration DTO")]
    public void Migrate_DryRun_Json_WritesMigrationDto()
    {
        var path = CreateIndex("cli_gaps_migrate_json");
        WriteCodecVersion(path, "*.nrm", CodecConstants.NormsVersion - 1);
        using var output = new StringWriter();
        using var error  = new StringWriter();

        int code = IndexCheckerCli.Run(["migrate", path, "--dry-run", "--json"], output, error);

        Assert.Equal(0, code);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.True(result.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.True(result.RootElement.GetProperty("succeeded").GetBoolean());
        using var directory = new MMapDirectory(path);
        var planned = IndexCodecMigrator.Plan(directory, new IndexCodecMigrationOptions { DryRun = true }).Actions;
        Assert.NotEmpty(planned);
        Assert.Equal(
            planned.Select(static action => (action.Kind.ToString(), action.FileName, action.Description)),
            result.RootElement.GetProperty("actions").EnumerateArray().Select(static action =>
                (action.GetProperty("kind").GetString()!, action.GetProperty("fileName").GetString(), action.GetProperty("description").GetString()!)));
        Assert.Empty(error.ToString());
    }

    #endregion

    #region WriteRestoreText

    [Fact(DisplayName = "IndexCheckerCli: Restore text output writes restore summary")]
    public void Restore_TextOutput_WritesRestoreSummary()
    {
        var indexPath   = CreateIndex("cli_gaps_restore_src");
        var backupPath  = Path.Combine(_fixture.Path, "cli_gaps_restore_backup");
        var restorePath = Path.Combine(_fixture.Path, "cli_gaps_restore_target");
        using var bOut = new StringWriter(); using var bErr = new StringWriter();
        IndexCheckerCli.Run(["backup", indexPath, backupPath], bOut, bErr);

        using var output = new StringWriter();
        using var error  = new StringWriter();
        int code = IndexCheckerCli.Run(["restore", backupPath, restorePath, "--overwrite"], output, error);

        Assert.Equal(0, code);
        string[] files = [.. Directory.GetFiles(indexPath).Select(static file => Path.GetFileName(file)).Where(static name => !name.EndsWith(".lock", StringComparison.Ordinal))];
        Assert.Equal(
            ["Restore", "Commit generation: 1", $"Target directory: {restorePath}", $"Files: {files.Length}", "Healthy: True"],
            output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.All(files, name => Assert.True(File.Exists(Path.Combine(restorePath, name)), name));
        Assert.Empty(error.ToString());
    }

    #endregion

    #region CliRestoreResultDto null ValidationResult branch

    [Fact(DisplayName = "IndexCheckerCli: Restore with skip-validation reports IsHealthy=true")]
    public void Restore_SkipValidation_IsHealthyTrue()
    {
        var indexPath   = CreateIndex("cli_gaps_restore_skipval_src");
        var backupPath  = Path.Combine(_fixture.Path, "cli_gaps_restore_skipval_backup");
        var restorePath = Path.Combine(_fixture.Path, "cli_gaps_restore_skipval_target");
        using var bOut = new StringWriter(); using var bErr = new StringWriter();
        IndexCheckerCli.Run(["backup", indexPath, backupPath], bOut, bErr);

        using var output = new StringWriter();
        using var error  = new StringWriter();
        int code = IndexCheckerCli.Run(
            ["restore", backupPath, restorePath, "--overwrite", "--skip-validation", "--json"],
            output, error);

        Assert.Equal(0, code);
        Assert.Contains("\"isHealthy\":true", output.ToString());
        Assert.Empty(error.ToString());
    }

    #endregion

    #region ShouldFail failOnWarnings fourth branch

    [Fact(DisplayName = "IndexCheckerCli: Check with fail-on-warnings and stale temp file returns ValidationErrors")]
    public void Check_FailOnWarnings_WithStaleTempFile_ReturnsValidationErrors()
    {
        var path = CreateIndex("cli_gaps_fail_on_warnings");
        using (var healthy = new StringWriter())
            Assert.Equal(CliExitCodes.Success, IndexCheckerCli.Run(["check", path, "--fail-on-warnings"], healthy, healthy));

        // Add a recognised stale temp file so IndexValidator emits a Warning issue.
        File.WriteAllBytes(Path.Combine(path, "segments_1.tmp"), [0x00]);

        using var output = new StringWriter();
        using var error  = new StringWriter();
        int code = IndexCheckerCli.Run(["check", path, "--fail-on-warnings"], output, error);

        Assert.Equal(CliExitCodes.ValidationErrors, code);
        Assert.Contains("segments_1.tmp", output.ToString());

        // Without the switch it is only a warning.
        using var tolerant = new StringWriter();
        Assert.Equal(CliExitCodes.Success, IndexCheckerCli.Run(["check", path], tolerant, error));
        Assert.Contains("segments_1.tmp", tolerant.ToString());
    }

    #endregion

    #region Helpers

    private string CreateIndex(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        using var dir    = new MMapDirectory(path);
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

    private static void AssertInventory(string path, string text)
    {
        string[] lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal([$"Index: {path}", "Commit generation: 1", "Segments: 1"], lines[..3]);
        Assert.StartsWith("Segment seg_0: docs=1, live=1, files=", lines[3], StringComparison.Ordinal);

        // Every file of the segment, with what is known about it.
        using var directory = new MMapDirectory(path);
        string[] files = [.. IndexFormatInspector.Inspect(directory).Segments.Single().Files.Select(static file => file.FileName)];
        Assert.Contains("seg_0.pos", files);
        Assert.Equal(files, lines.Where(static line => line.StartsWith("  seg_", StringComparison.Ordinal)).Select(static line => line.Trim()));
        Assert.Equal(files.Length, lines.Count(static line => line == "    current: True"));
    }

    private static void AssertActions(IReadOnlyList<IndexCodecMigrationAction> actions, string text)
    {
        Assert.NotEmpty(actions);
        string[] lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.All(actions, action => Assert.Contains($"{action.Kind} {action.FileName ?? "-"} {action.Description}", lines));
    }

    #endregion
}
