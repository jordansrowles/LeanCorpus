using System.Text.Json;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Serialisation;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>What a commit file may not contain, and that a commit file with it counts for nothing.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Index)]
public sealed class CommitDataTests : IDisposable
{
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "commit_data_");

    public CommitDataTests() => Directory.CreateDirectory(_path);

    public static TheoryData<string, string> Faults => new()
    {
        { "no segment list", "null Segments list" },
        { "negative generation", "negative Generation" },
        { "empty field name", "empty field name or analysis identity" },
        { "empty identity", "empty field name or analysis identity" },
        { "state missing", "exactly one segment state" },
        { "state null", "null state for segment" },
        { "state of another segment", "names 'seg_9', expected 'seg_0'" },
        { "state without a name", "null or empty SegmentId" },
        { "negative deletion generation", "negative deletion generation" },
        { "negative live count", "negative LiveDocCount" },
        { "negative soft-delete time", "negative soft-delete timestamp" },
    };

    [Theory(DisplayName = "Commit data: Each fault is refused by name")]
    [MemberData(nameof(Faults))]
    public void Validate_RefusesTheFault(string fault, string message)
    {
        Sound().Validate();

        Assert.Contains(message, Assert.Throws<InvalidDataException>(With(fault).Validate).Message, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Commit data: A retained commit with a fault keeps no files")]
    [InlineData("empty identity")]
    [InlineData("state of another segment")]
    [InlineData("negative deletion generation")]
    public void ReadRetainedCommits_LeavesOutAFaultyCommit(string fault)
    {
        Write(Sound(), generation: 1);
        Write(With(fault), generation: 2);

        Assert.Equal([1], IndexRecovery.ReadRetainedCommits(_path, includePrepared: true).Select(static commit => commit.Generation));
    }

    public void Dispose() => Directory.Delete(_path, recursive: true);

    private void Write(CommitData commit, int generation)
    {
        commit.Generation = generation;
        File.WriteAllText(Path.Combine(_path, $"segments_{generation}"),
            CommitFileFormat.Wrap(JsonSerializer.Serialize(commit, LeanCorpusJsonContext.Default.CommitData)));
    }

    private static CommitData Sound() => new()
    {
        Generation = 2,
        Segments = ["seg_0"],
        SegmentStates = [State()],
        FieldAnalysisIdentities = new Dictionary<string, string> { ["body"] = "standard" }
    };

    private static SegmentCommitState State(string name = "seg_0", int? deletions = null, int live = 1, long? softDelete = null)
        => new() { SegmentId = name, DelGeneration = deletions, LiveDocCount = live, EarliestSoftDeleteTimestamp = softDelete };

    private static CommitData With(string fault)
    {
        var commit = Sound();
        switch (fault)
        {
            case "no segment list": commit.Segments = null!; break;
            case "negative generation": commit.Generation = -1; break;
            case "empty field name": commit.FieldAnalysisIdentities![""] = "standard"; break;
            case "empty identity": commit.FieldAnalysisIdentities!["title"] = ""; break;
            case "state missing": commit.SegmentStates!.Clear(); break;
            case "state null": commit.SegmentStates![0] = null!; break;
            case "state of another segment": commit.SegmentStates![0] = State("seg_9"); break;
            case "state without a name": commit.SegmentStates![0] = State(" "); break;
            case "negative deletion generation": commit.SegmentStates![0] = State(deletions: -1); break;
            case "negative live count": commit.SegmentStates![0] = State(live: -1); break;
            case "negative soft-delete time": commit.SegmentStates![0] = State(softDelete: -1); break;
            default: throw new ArgumentOutOfRangeException(nameof(fault));
        }

        return commit;
    }
}
