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
/// commits. Known coverage comes from this fixed
/// matrix rather than from random percentages.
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
        string[] commands = replay.Commands ?? throw new InvalidDataException("A storage replay needs its command sequence.");
        string open = commands.FirstOrDefault(command => command.StartsWith("Open(", StringComparison.Ordinal))
            ?? throw new InvalidDataException("A storage replay must open a writer.");
        bool durable = open.Contains("durable=True", StringComparison.Ordinal);
        bool compound = open.Contains("compound=True", StringComparison.Ordinal);
        bool prepared = commands.Contains("PrepareCommit()");
        var point = Points(compound).SingleOrDefault(candidate => candidate.Name == replay.Id.Region)
            ?? throw new InvalidDataException($"The replay names an unknown fault point '{replay.Id.Region}'.");
        var rules = StorageScenario.FromPlan(replay.Io ?? throw new InvalidDataException("A storage replay needs an I/O plan.")).Rules;
        if (rules.Length != 1)
            throw new InvalidDataException("A storage matrix replay holds exactly one rule.");

        string template = Directory.CreateDirectory(Path.Combine(fixture.Path, "replay-" + Guid.NewGuid().ToString("N"))).FullName;
        int generation = ChaosIndexes.Create(template, ChaosIndexes.Config(durable, compound), "first", "second");
        string root = ChaosRoots.CopyFlat(template, Path.Combine(fixture.Path, Guid.NewGuid().ToString("N")));
        Run(root, generation, rules[0], point, durable, compound, prepared, replay, out bool hit);
        Assert.True(hit, "The replayed fault did not fire.");
    }

    [Fact]
    public void CommitFaultMatrixPreservesTheReportedGeneration()
    {
        var hits = new Dictionary<string, int>(StringComparer.Ordinal);
        var outcomes = new List<string>();
        // Prepared commits use loose segments only: the compound layout adds nothing to the marker path.
        foreach (var (durable, compound, prepared) in new[]
        {
            (true, false, false), (true, true, false), (false, false, false), (false, true, false),
            (true, false, true), (false, false, true)
        })
        {
            string template = Directory.CreateDirectory(Path.Combine(fixture.Path, $"template-{durable}-{compound}-{prepared}")).FullName;
            int generation = ChaosIndexes.Create(template, ChaosIndexes.Config(durable, compound), "first", "second");
            Assert.Equal(2, generation);
            foreach (var point in Points(compound))
            foreach (int occurrence in new[] { 1, 2 })
            {
                string label = $"{point.Name} #{occurrence} durable={durable} compound={compound} prepared={prepared}";
                string root = ChaosRoots.CopyFlat(template, Path.Combine(fixture.Path, Guid.NewGuid().ToString("N")));
                var rule = new StorageRule(point.Operation, point.Effect, point.Suffix, occurrence, point.Bytes, point.After, point.RelativePath);
                var replay = new ChaosReplayEnvelope(1, new("storage", point.Name, label), [], [])
                {
                    Kind = ChaosReplayKind.Storage,
                    Io = new StorageScenario(null, [rule]).ToPlan(),
                    Commands = [$"Open(durable={durable}, compound={compound})", "Add(third)", "Arm()",
                        .. prepared ? new[] { "PrepareCommit()" } : [], "Commit()", "Restart()"]
                };
                string outcome = Run(root, generation, rule, point, durable, compound, prepared, replay, out bool hit);
                if (hit)
                    hits[point.Name] = hits.GetValueOrDefault(point.Name) + 1;
                outcomes.Add($"{label}: {outcome}");
            }
        }

        // Every fault point must actually fire somewhere, or the matrix is not covering it.
        var missing = Points(false).Select(point => point.Name).Where(name => !hits.ContainsKey(name)).ToArray();
        if (missing.Length > 0)
            TestContext.Current.AddAttachment("Storage matrix", string.Join(Environment.NewLine, outcomes));
        Assert.Empty(missing);
    }

    private static string Run(string root, int generation, StorageRule rule, FaultPoint point, bool durable, bool compound,
        bool prepared, ChaosReplayEnvelope replay, out bool hit)
    {
        string outcome = "";
        bool fired = false;
        StorageFaultPlan? captured = null;
        var evidence = new ChaosEvidence().Replay(() => replay).Directory(root).Text("Outcome", () => outcome);
        evidence.Run(() =>
        {
            int reported;
            Exception? failure = null;
            using (var plan = new StorageFaultPlan(root, rule))
            {
                captured = plan;
                evidence.Plan(plan);
                var writer = new IndexWriter(new MMapDirectory(root), ChaosIndexes.Config(durable, compound));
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

            // The edge comes from the observed order: a fault after the publication rename is past N + 1.
            string[] trace = captured!.Trace.Split(Environment.NewLine);
            int published = Array.FindIndex(trace, line => line.EndsWith(" " + nameof(StoreCheckpoint.AfterCommitPublication), StringComparison.Ordinal));
            int faulted = Array.FindIndex(trace, line => line.Contains(' ' + rule.Operation.ToString() + ' ', StringComparison.Ordinal));
            var observed = faulted < 0 ? (Edge?)null
                : published >= 0 && published < faulted ? Edge.AfterPublication
                : point.Edge == Edge.Publication ? Edge.Publication : Edge.BeforePublication;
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
            Assert.Equal(1, ChaosIndexes.Hits(root, "first"));
            Assert.Equal(1, ChaosIndexes.Hits(root, "second"));
            Assert.Equal(recovered - generation, ChaosIndexes.Hits(root, "third"));
        });
        hit = fired;
        GC.KeepAlive(captured);
        return outcome;
    }
}
