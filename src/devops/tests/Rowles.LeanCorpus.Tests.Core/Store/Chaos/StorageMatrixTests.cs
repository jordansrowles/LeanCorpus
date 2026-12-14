using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Evidence;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Fixtures;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Indexing;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

namespace Rowles.LeanCorpus.Tests.Core.Store.Chaos;

/// <summary>
/// The deterministic I/O matrix: every fault point of a commit, at two occurrences, for loose and
/// compound segments, durable and non-durable commits, and one-step and prepared (two-phase)
/// commits. Each cell asserts its expected hit or exclusion.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Store)]
public sealed class StorageMatrixTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    /// <summary>Where a fault lands relative to publication of generation N + 1.</summary>
    private enum Edge { BeforePublication, Publication, AfterPublication }

    private sealed record FaultPoint(string Name, FileOperation Operation, StorageEffect Effect, string Suffix, Edge Edge,
        StoreCheckpoint? After = null, int Bytes = 0, bool CommitMayContinue = false, string? RelativePath = null);

    // Suffixes resolve against generation N + 1 = 3 after the two-segment template commits.
    private static FaultPoint[] Points(bool compound)
    {
        // The template commits seg_0 and seg_1, so the attempted commit writes seg_2.
        string extension = compound ? ".cfs" : ".pos";
        string data = "seg_2" + extension;
        return
        [
            new("create data", FileOperation.Open, StorageEffect.Fail, extension, Edge.BeforePublication, RelativePath: data),
            new("deny data", FileOperation.Open, StorageEffect.Deny, extension, Edge.BeforePublication, RelativePath: data),
            new("fail before data write", FileOperation.Write, StorageEffect.Fail, extension, Edge.BeforePublication, RelativePath: data),
            new("partial data write", FileOperation.Write, StorageEffect.PartialWrite, extension, Edge.BeforePublication, Bytes: 2, RelativePath: data),
            new("exhausted disk", FileOperation.Write, StorageEffect.PartialWrite, extension, Edge.BeforePublication, Bytes: 0, RelativePath: data),
            new("flush marker", FileOperation.Flush, StorageEffect.Fail, ".tmp", Edge.BeforePublication),
            new("sync data", FileOperation.SyncFile, StorageEffect.Fail, extension, Edge.BeforePublication, RelativePath: data),
            new("partial marker", FileOperation.Write, StorageEffect.PartialWrite, ".tmp", Edge.BeforePublication, Bytes: 1),
            new("armed partial marker", FileOperation.Write, StorageEffect.PartialWrite, ".tmp", Edge.BeforePublication,
                StoreCheckpoint.DataFilesPersisted, Bytes: 1),
            new("pending move", FileOperation.Move, StorageEffect.Fail, ".pending", Edge.BeforePublication),
            new("directory barrier", FileOperation.SyncDirectory, StorageEffect.Fail, "", Edge.BeforePublication),
            new("publication move", FileOperation.Move, StorageEffect.Fail, "segments_3", Edge.Publication),
            new("armed publication move", FileOperation.Move, StorageEffect.Fail, "segments_3", Edge.Publication,
                StoreCheckpoint.BeforeCommitPublication),
            new("published barrier", FileOperation.SyncDirectory, StorageEffect.Fail, "", Edge.AfterPublication,
                StoreCheckpoint.AfterCommitPublication),
            new("cleanup delete", FileOperation.Delete, StorageEffect.Fail, "segments_2", Edge.AfterPublication,
                StoreCheckpoint.AfterCommitPublication, CommitMayContinue: true),
        ];
    }

    // A published-rename failure, saved from the matrix.
    private const string SavedPublicationMove =
        "{\"Version\":1,\"Id\":{\"Format\":\"storage\",\"Region\":\"publication move\",\"Scenario\":\"saved\"},\"Steps\":[],\"SegmentEnds\":[]," +
        "\"Kind\":\"Storage\",\"Io\":{\"Rules\":[{\"Operation\":\"Move\",\"Effect\":\"Fail\",\"Suffix\":\"segments_3\",\"Occurrence\":1,\"Bytes\":0}]}," +
        "\"Commands\":[\"Open(durable=True, compound=False)\",\"Add(third)\",\"Arm()\",\"Commit()\",\"Restart()\"]}";

    /// <summary>
    /// Replays one storage case. Set CHAOS_REPLAY_FILE to an absolute path holding a saved
    /// <c>Chaos replay</c> attachment of kind Storage; without it, the saved case above runs.
    /// </summary>
    [Fact]
    public void ReplayStorageCase()
    {
        var replay = ChaosReplayFile.TryRead(ChaosReplayKind.Storage) ?? ChaosReplayEnvelope.Parse(SavedPublicationMove);
        TestContext.Current.TestOutputHelper?.WriteLine(replay.Serialise());
        Execute(replay);
    }

    [Fact]
    public void SuppliedReplaysCannotFallBackToTheSavedCase()
    {
        string path = Path.Combine(fixture.Path, "wrong-kind.json");
        File.WriteAllText(path, SavedPublicationMove);
        Assert.Throws<InvalidDataException>(() => ChaosReplayFile.Read(path, ChaosReplayKind.Recovery));
        var saved = ChaosReplayEnvelope.Parse(SavedPublicationMove);
        Assert.Throws<InvalidDataException>(() => Execute(saved with { Commands = [.. saved.Commands!.Reverse()] }));
        Assert.Throws<InvalidDataException>(() => Execute(saved with { Commands = ["Open(durable=True)"] }));
        Assert.Throws<InvalidDataException>(() => Execute(saved with { Io = new(1, saved.Io!.Rules) }));
    }

    private static string[] Commands(bool durable, bool compound, bool prepared) =>
        [$"Open(durable={durable}, compound={compound})", "Add(third)", "Arm()",
            .. prepared ? new[] { "PrepareCommit()" } : [], "Commit()", "Restart()"];

    private string NewRoot() => Directory.CreateDirectory(Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"))).FullName;

    private void Execute(ChaosReplayEnvelope replay, string? template = null)
    {
        if (replay.Id.Format != "storage" || replay.Kind != ChaosReplayKind.Storage ||
            replay.Commands is not { } commands || replay.Io is null || replay.Steps.Length != 0 || replay.SegmentEnds.Length != 0)
            throw new InvalidDataException("Expected a storage plan with commands.");
        if (commands is [var command] && command.StartsWith("Exercise(", StringComparison.Ordinal))
        {
            StorageProfileExecutor.Run(NewRoot(), replay);
            return;
        }

        foreach (var (durable, compound, prepared) in Configurations)
        {
            if (!commands.SequenceEqual(Commands(durable, compound, prepared)))
                continue;
            var point = Points(compound).SingleOrDefault(candidate => candidate.Name == replay.Id.Region)
                ?? throw new InvalidDataException("Unknown commit fault point.");
            var scenario = StorageScenario.FromPlan(replay.Io);
            if (scenario.Budget is not null || scenario.Rules is not [var rule] ||
                rule != new StorageRule(point.Operation, point.Effect, point.Suffix, rule.Occurrence, rule.Bytes, point.After, point.RelativePath))
                throw new InvalidDataException("Expected a single matching commit fault.");
            if (template is null)
            {
                template = NewRoot();
                Assert.Equal(2, ChaosIndexes.Create(template, ChaosIndexes.Config(durable, compound), "first", "second"));
            }
            Run(ChaosRoots.CopyFlat(template, NewRoot()), 2, rule, point, durable, compound, prepared, replay);
            return;
        }
        throw new InvalidDataException("Unsupported or out-of-order storage commands.");
    }

    private static readonly (bool Durable, bool Compound, bool Prepared)[] Configurations =
    [
        (true, false, false), (true, true, false), (false, false, false), (false, true, false),
        (true, false, true), (false, false, true)
    ];

    // The small loose segment is written in one buffer. Compound packing copies it instead.
    // Only prepared commits rename a pending marker. Non-durable commits omit persistence barriers.
    private static int ExpectedOccurrences(string point, bool durable, bool compound, bool prepared) => point switch
    {
        "create data" or "deny data" or "flush marker" or "partial marker" => 2,
        "fail before data write" or "partial data write" or "exhausted disk" => compound ? 0 : 1,
        "sync data" or "published barrier" => durable ? 1 : 0,
        "armed partial marker" or "directory barrier" => durable ? 2 : 0,
        "pending move" => prepared ? 1 : 0,
        "publication move" or "armed publication move" or "cleanup delete" => 1,
        _ => throw new InvalidOperationException($"No coverage contract for {point}.")
    };

    [Fact]
    public void CommitFaultMatrixPreservesTheReportedGeneration()
    {
        foreach (var (durable, compound, prepared) in Configurations)
        {
            string template = Directory.CreateDirectory(Path.Combine(fixture.Path, $"template-{durable}-{compound}-{prepared}")).FullName;
            int generation = ChaosIndexes.Create(template, ChaosIndexes.Config(durable, compound), "first", "second");
            Assert.Equal(2, generation);
            foreach (var point in Points(compound))
            foreach (int occurrence in new[] { 1, 2 })
            {
                string label = $"{point.Name} #{occurrence} durable={durable} compound={compound} prepared={prepared}";
                var rule = new StorageRule(point.Operation, point.Effect, point.Suffix, occurrence, point.Bytes, point.After, point.RelativePath);
                var replay = new ChaosReplayEnvelope(1, new("storage", point.Name, label), [], [])
                {
                    Kind = ChaosReplayKind.Storage,
                    Io = new StorageScenario(null, [rule]).ToPlan(),
                    Commands = Commands(durable, compound, prepared)
                };
                ReplayEvidence.Check(replay, candidate => Execute(candidate, template));
            }
        }
    }

    private static void Run(string root, int generation, StorageRule rule, FaultPoint point, bool durable, bool compound,
        bool prepared, ChaosReplayEnvelope replay)
    {
        string outcome = "";

        var evidence = new ChaosEvidence().Replay(() => replay).Directory(root).Text("Outcome", () => outcome);
        evidence.Run(() =>
        {
            bool fired;
            bool? afterPublication;
            int reported;
            Exception? failure = null;
            using (var plan = new StorageFaultPlan(root, rule))
            {
                evidence.Plan(plan);
                var writer = new IndexWriter(new MMapDirectory(root), ChaosIndexes.Config(durable, compound));
                evidence.Writer(writer);
                try
                {
                    ChaosIndexes.Add(writer, "third");
                    using (var observer = writer.RegisterCheckpointObserver(plan.Reach))
                    {
                        try
                        {
                            if (prepared)
                                writer.PrepareCommit();
                            writer.Commit();
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failure = error; }
                        Assert.Null(observer.Failure);
                    }
                    reported = writer.CurrentCommitGeneration;
                    fired = plan.HitCount(0) >= rule.Occurrence;
                    afterPublication = plan.FirstFaultAfterPublication;
                    if (failure is not null)
                    {
                        try { writer.Rollback(); }
                        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException) { }
                    }
                }
                finally
                {
                    try { writer.Dispose(); }
                    catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException) { }
                }
                Assert.Null(plan.ObservationFailure);
                Assert.Equal(0, plan.OpenStreams);
            }

            var observed = afterPublication is null ? (Edge?)null
                : afterPublication.Value ? Edge.AfterPublication
                : point.Edge == Edge.Publication ? Edge.Publication : Edge.BeforePublication;
            bool expected = rule.Occurrence <= ExpectedOccurrences(point.Name, durable, compound, prepared);
            Assert.True(expected == fired, $"{replay.Id.Scenario}: expected hit={expected}, observed hit={fired}.");
            if (rule.Occurrence == 1 && observed is not null)
                Assert.Equal(point.Edge, observed);

            int recovered = ChaosIndexes.Generation(root);
            outcome = $"hit={fired} edge={observed} failure={failure?.GetType().Name ?? "none"} reported={reported} recovered={recovered}";
            if (!fired)
            {
                // An unmatched or unarmed rule must not change the commit.
                Assert.Null(failure);
                Assert.Equal(generation + 1, recovered);
            }
            else if (failure is null)
                Assert.True(point.CommitMayContinue, $"The fault was absorbed: {outcome}");

            // The writer reports exactly what a fresh process recovers.
            Assert.Equal(reported, recovered);
            Assert.Equal(failure is null || observed == Edge.AfterPublication ? generation + 1 : generation, recovered);
            using var directory = new MMapDirectory(root);
            using var searcher = new IndexSearcher(directory);
            Assert.Equal(1, ChaosIndexes.Hits(searcher, "first"));
            Assert.Equal(1, ChaosIndexes.Hits(searcher, "second"));
            Assert.Equal(recovered - generation, ChaosIndexes.Hits(searcher, "third"));
        });
    }
}
