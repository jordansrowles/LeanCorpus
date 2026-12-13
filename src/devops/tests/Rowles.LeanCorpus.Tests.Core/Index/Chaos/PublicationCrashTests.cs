using System.Diagnostics;
using System.Reflection;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index;

[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class PublicationCrashTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    private const string ChildRoot = "LEANCORPUS_CHAOS_PUBLICATION_ROOT";
    private const string ChildPoint = "LEANCORPUS_CHAOS_PUBLICATION_POINT";

    [Fact]
    public async Task PublicationRecoversAfterProcessTermination()
    {
        if (Environment.GetEnvironmentVariable(ChildRoot) is { } root)
        {
            var point = Enum.Parse<StoreCheckpoint>(Environment.GetEnvironmentVariable(ChildPoint)!);
            using var directory = new MMapDirectory(Path.Combine(root, "index"));
            using var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = true });
            Add(writer, "second");
            using var observer = writer.RegisterCheckpointObserver(reached =>
            {
                if (point != reached)
                    return;
                File.WriteAllText(Path.Combine(root, "reached"), reached.ToString());
                using var hold = new ManualResetEventSlim();
                hold.Wait(TimeSpan.FromSeconds(60));
            });
            writer.Commit();
            Assert.Fail($"Child was not stopped at {point}. Observer error {observer.Failure}");
        }

        foreach (var point in new[] { StoreCheckpoint.BeforeCommitPublication, StoreCheckpoint.AfterCommitPublication,
                     StoreCheckpoint.AfterPublicationDirectoryPersist, StoreCheckpoint.CommitReturned })
        {
            string work = Directory.CreateDirectory(Path.Combine(fixture.Path, point.ToString())).FullName;
            string index = Path.Combine(work, "index");
            int generation;
            using (var writer = new IndexWriter(new MMapDirectory(index), new IndexWriterConfig { DurableCommits = true }))
            {
                Add(writer, "first");
                writer.Commit();
                generation = writer.CurrentCommitGeneration;
            }
            await CrashAsync(work, point, TestContext.Current.CancellationToken);
            using var reopened = new IndexWriter(new MMapDirectory(index), new IndexWriterConfig { DurableCommits = true });
            if (point == StoreCheckpoint.AfterCommitPublication)
                Assert.InRange(reopened.CurrentCommitGeneration, generation, generation + 1);
            else
                Assert.Equal(point == StoreCheckpoint.BeforeCommitPublication ? generation : generation + 1, reopened.CurrentCommitGeneration);
            using var searcher = new IndexSearcher(new MMapDirectory(index));
            Assert.Equal(1, searcher.Search(new TermQuery("id", "first"), 2, TestContext.Current.CancellationToken).TotalHits);
            Assert.Equal(reopened.CurrentCommitGeneration - generation,
                searcher.Search(new TermQuery("id", "second"), 2, TestContext.Current.CancellationToken).TotalHits);
        }
    }

    private static void Add(IndexWriter writer, string id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id, true));
        writer.AddDocument(document);
    }

    private static async Task CrashAsync(string root, StoreCheckpoint point, CancellationToken token)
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
        start.Environment[ChildPoint] = point.ToString();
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
