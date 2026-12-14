using System.Diagnostics;
using System.Reflection;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Evidence;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Fixtures;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Indexing;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos;

[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class PublicationCrashTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    private const string ChildRoot = "LEANCORPUS_CHAOS_PUBLICATION_ROOT";
    private const string ChildPoint = "LEANCORPUS_CHAOS_PUBLICATION_POINT";

    private enum Copy { Crash, Normal, Aggressive }

    /// <summary>
    /// A child commits generation N + 1 under a journalled durability oracle and is killed at a
    /// publication point. The parent recovers three copies of what the child left: as killed
    /// (process crash), and reconciled for a power loss in Normal and Aggressive mode.
    /// </summary>
    [Fact]
    public async Task PublicationRecoversAfterProcessTermination()
    {
        if (Environment.GetEnvironmentVariable(ChildRoot) is { } root)
        {
            RunChild(root, Environment.GetEnvironmentVariable(ChildPoint)!);
            return;
        }

        string[] scenarios = [nameof(StoreCheckpoint.BeforeCommitPublication), nameof(StoreCheckpoint.AfterCommitPublication),
            nameof(StoreCheckpoint.AfterPublicationDirectoryPersist), nameof(StoreCheckpoint.CommitReturned), "FailedRename", "PartialMarker"];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = TestContext.Current.CancellationToken };
        await Parallel.ForEachAsync(scenarios, options, async (point, token) =>
        {
            string work = Directory.CreateDirectory(Path.Combine(fixture.Path, point)).FullName;
            string index = Path.Combine(work, "index");
            int generation;
            using (var writer = new IndexWriter(new MMapDirectory(index), new IndexWriterConfig { DurableCommits = true }))
            {
                Add(writer, "first");
                await writer.CommitAsync(token);
                generation = writer.CurrentCommitGeneration;
            }
            await CrashAsync(work, point, token);

            string journal = Path.Combine(work, "journal");
            Assert.True(File.Exists(journal), $"The child at {point} wrote no durability journal.");
            var oracle = DurabilityOracle.Load(index, journal);
            foreach (var copy in Enum.GetValues<Copy>())
            {
                string target = ChaosRoots.CopyFlat(index, Path.Combine(work, copy.ToString()));
                if (copy != Copy.Crash)
                    oracle.Reconcile(copy == Copy.Normal ? PowerLossMode.Normal : PowerLossMode.Aggressive, target);
                new ChaosEvidence().Text("Durability journal", () => File.ReadAllText(journal))
                    .Text("Recovered copy", () => string.Join(Environment.NewLine, Directory.EnumerateFiles(target)
                        .Order(StringComparer.Ordinal).Select(file => $"{Path.GetFileName(file)} {new FileInfo(file).Length}")))
                    .Run(() => Verify(target, point, copy, generation, token));
            }
        });
    }

    private static void Verify(string index, string point, Copy copy, int generation, CancellationToken token)
    {
        using var reopened = new IndexWriter(new MMapDirectory(index), new IndexWriterConfig { DurableCommits = true });
        int recovered = reopened.CurrentCommitGeneration;
        string label = $"{point} {copy}: recovered generation {recovered}, committed {generation}";
        switch (point)
        {
            case nameof(StoreCheckpoint.BeforeCommitPublication) or "FailedRename" or "PartialMarker":
                Assert.True(recovered == generation, label);
                break;
            case nameof(StoreCheckpoint.AfterCommitPublication):
                // The rename happened but no barrier persisted it: a crash may see either, a
                // namespace-preserving power loss sees it, and a reverting one does not.
                if (copy == Copy.Crash)
                    Assert.True(recovered == generation || recovered == generation + 1, label);
                else
                    Assert.True(recovered == (copy == Copy.Normal ? generation + 1 : generation), label);
                break;
            default:
                Assert.True(recovered == generation + 1, label);
                break;
        }
        using var searcher = new IndexSearcher(new MMapDirectory(index));
        Assert.Equal(1, searcher.Search(new TermQuery("id", "first"), 2, token).TotalHits);
        Assert.Equal(recovered - generation, searcher.Search(new TermQuery("id", "second"), 2, token).TotalHits);
    }

    private static void RunChild(string root, string scenario)
    {
        string index = Path.Combine(root, "index");
        int next = ChaosIndexes.Generation(index) + 1;
        var rules = scenario switch
        {
            "FailedRename" => [new StorageRule(FileOperation.Move, StorageEffect.Fail, $"segments_{next}",
                After: StoreCheckpoint.CommitMarkerTemporaryPersisted)],
            "PartialMarker" => [new StorageRule(FileOperation.Write, StorageEffect.PartialWrite, ".tmp", Bytes: 1,
                After: StoreCheckpoint.DataFilesPersisted)],
            _ => Array.Empty<StorageRule>()
        };
        // The oracle journals every data and namespace barrier so the parent can reconcile after the kill.
        var oracle = new DurabilityOracle(index, Path.Combine(root, "journal"));
        oracle.CaptureBaseline();
        using var faults = new StorageFaultPlan(index, byteBudget: null, durability: oracle, rules);
        using var directory = new MMapDirectory(index);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = true });
        Add(writer, "second");
        void SignalAndWait()
        {
            File.WriteAllText(Path.Combine(root, "reached"), scenario);
            using var hold = new ManualResetEventSlim();
            hold.Wait(TimeSpan.FromSeconds(60));
        }

        if (rules.Length > 0)
        {
            using var checkpoints = writer.RegisterCheckpointObserver(faults.Reach);
            Assert.ThrowsAny<IOException>(() => writer.Commit());
            Assert.Null(checkpoints.Failure);
            Assert.True(faults.HitCount(0) > 0);
            Assert.Null(faults.ObservationFailure);
            SignalAndWait();
            Assert.Fail($"Child was not stopped after {scenario}.");
        }

        var target = Enum.Parse<StoreCheckpoint>(scenario);
        using var observer = writer.RegisterCheckpointObserver(reached =>
        {
            if (target == reached)
                SignalAndWait();
        });
        writer.Commit();
        Assert.Fail($"Child was not stopped at {target}. Observer error {observer.Failure}");
    }

    private static void Add(IndexWriter writer, string id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id, true));
        writer.AddDocument(document);
    }

    private static async Task CrashAsync(string root, string point, CancellationToken token)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add($"FullyQualifiedName={typeof(PublicationCrashTests).FullName}.{nameof(PublicationRecoversAfterProcessTermination)}");
        start.Environment[ChildRoot] = root;
        start.Environment[ChildPoint] = point;
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = child.StandardError.ReadToEndAsync(CancellationToken.None);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            while (!File.Exists(Path.Combine(root, "reached")))
            {
                if (child.HasExited)
                    Assert.Fail($"Child exited before {point}. {await output} {await error}");
                await Task.Delay(20, deadline.Token);
            }
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(deadline.Token);
            Assert.NotEqual(0, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
            await Task.WhenAll(output, error);
        }
    }
}
