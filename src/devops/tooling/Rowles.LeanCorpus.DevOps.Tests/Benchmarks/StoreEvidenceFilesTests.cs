using Rowles.LeanCorpus.DevOps.Benchmarks;

namespace Rowles.LeanCorpus.DevOps.Tests.Benchmarks;

public sealed class StoreEvidenceFilesTests : IDisposable
{
    private const string ValidRecord =
        """{"schemaVersion":1,"environmentInstanceId":"abc","benchmark":"WindowsFileSystemBenchmarks","scenario":"reopened","iteration":0,"parameters":{"DurableCommits":"true"},"commits":[{"phases":[],"durability":{}}],"lifecycles":["reopened-first"],"fileSystem":{},"physicalFiles":3}""";

    private readonly string _run = RepositoryTemporaryStorage.NewPath("devops-tests", "store evidence ");
    private readonly string _project;

    public StoreEvidenceFilesTests()
    {
        _project = Path.Combine(_run, "core", "000");
        Directory.CreateDirectory(_project);
    }

    public void Dispose()
    {
        if (Directory.Exists(_run))
            Directory.Delete(_run, recursive: true);
    }

    [Fact]
    public void A_child_without_store_evidence_is_not_a_failure()
    {
        var artifacts = new List<string>();

        Assert.Null(StoreEvidenceFiles.Collect(_run, _project, artifacts));
        Assert.Empty(artifacts);
    }

    [Fact]
    public void Valid_records_are_collected_as_run_artifacts()
    {
        var file = WriteEvidence(ValidRecord + "\n" + ValidRecord + "\n");
        var artifacts = new List<string>();

        Assert.Null(StoreEvidenceFiles.Collect(_run, _project, artifacts));
        Assert.Equal(["core/000/store-evidence/" + Path.GetFileName(file)], artifacts);
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("""{"schemaVersion":2}""", "schemaVersion must be 1")]
    [InlineData("""{"schemaVersion":1,"environmentInstanceId":"a","benchmark":"b","parameters":{},"fileSystem":{},"commits":[],"lifecycles":[]}""", "'scenario' is missing")]
    [InlineData("""{"schemaVersion":1,"environmentInstanceId":"a","benchmark":"b","scenario":"c","parameters":{},"fileSystem":{},"commits":[{"phases":[],"durability":{}}],"lifecycles":[]}""", "every commit needs a lifecycle")]
    [InlineData("""{"schemaVersion":1,"environmentInstanceId":"a","benchmark":"b","scenario":"c","parameters":{},"fileSystem":{},"commits":[{"phases":[]}],"lifecycles":["fresh"]}""", "lacks its phases or durability")]
    public void A_malformed_record_fails_collection_with_its_line(string record, string expected)
    {
        WriteEvidence(ValidRecord + "\n" + record + "\n");
        var artifacts = new List<string>();

        var failure = StoreEvidenceFiles.Collect(_run, _project, artifacts);

        Assert.NotNull(failure);
        Assert.Contains("line 2", failure, StringComparison.Ordinal);
        Assert.Contains(expected, failure, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_evidence_file_fails()
    {
        foreach (string text in new[] { string.Empty, "\n", " \n\t\n\n" })
        {
            WriteEvidence(text);

            Assert.Contains("is empty", StoreEvidenceFiles.Collect(_run, _project, []), StringComparison.Ordinal);
        }
    }

    private string WriteEvidence(string content)
    {
        var directory = Path.Combine(_project, StoreEvidenceFiles.DirectoryName);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "1234.ndjson");
        File.WriteAllText(path, content);
        return path;
    }
}
