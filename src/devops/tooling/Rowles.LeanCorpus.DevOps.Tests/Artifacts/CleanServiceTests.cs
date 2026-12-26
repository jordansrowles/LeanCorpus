using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Tests.Artifacts;

public sealed class CleanServiceTests
{
    [Fact]
    public async Task DefaultTargetRemovesLegacyDefaultSetsAndPreservesPackageAndBenchmarkData()
    {
        using var checkout = TemporaryCheckout.Create();
        var paths = new ArtifactPaths(checkout.Root);
        var store = new ArtifactRunStore(paths);
        string[] removed = [.. new[] { "bin/output", "obj/output", "publish/output", "build/output", "test/output", "coverage/output", "diagnostics/output", "docs/output", "temp/output" }
            .Select(relative => CreateFile(paths.ArtifactRoot, relative))];

        foreach (var relative in new[] { "package/release/package.nupkg", "benchmark/cache/data/corpus.bin", "benchmark/runs/previous/report.json", "dataforge/reference/corpus.bin", "lab/runs/previous/preparation/workload.dll" })
        {
            CreateFile(paths.ArtifactRoot, relative);
        }

        var service = new CleanService(paths, store);
        var result = await service.CleanAsync(new CleanRequest { Checkout = checkout.Identity, Target = "default" }, TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.All(removed, static path => Assert.False(File.Exists(path), path));
        Assert.True(File.Exists(Path.Combine(paths.ArtifactRoot, "package", "release", "package.nupkg")));
        Assert.True(File.Exists(Path.Combine(paths.ArtifactRoot, "benchmark", "cache", "data", "corpus.bin")));
        Assert.True(File.Exists(Path.Combine(paths.ArtifactRoot, "benchmark", "runs", "previous", "report.json")));
        Assert.True(File.Exists(Path.Combine(paths.ArtifactRoot, "dataforge", "reference", "corpus.bin")));
        Assert.True(File.Exists(Path.Combine(paths.ArtifactRoot, "lab", "runs", "previous", "preparation", "workload.dll")));
    }

    [Fact]
    public async Task BuildTargetPreservesActiveRunAndRemovesOtherOwnedBuildFiles()
    {
        using var checkout = TemporaryCheckout.Create();
        var paths = new ArtifactPaths(checkout.Root);
        var store = new ArtifactRunStore(paths);
        var active = await store.StartAsync("build", cancellationToken: TestContext.Current.CancellationToken);
        CreateFile(paths.ArtifactRoot, "build/old/output.log");
        string activeFile = $"build/runs/{active.RunId:D}/logs/compiler.log";
        CreateFile(paths.ArtifactRoot, activeFile);
        var service = new CleanService(paths, store);

        var result = await service.CleanAsync(new CleanRequest { Checkout = checkout.Identity, Target = "build" }, TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.True(File.Exists(Path.Combine(paths.BuildRunRoot, active.RunId.ToString("D"), "run.json")));
        Assert.True(File.Exists(Path.Combine(paths.ArtifactRoot, activeFile)));
        Assert.False(File.Exists(Path.Combine(paths.ArtifactRoot, "build", "old", "output.log")));
        var cleanManifest = await store.ReadAsync(result.RunId!.Value, TestContext.Current.CancellationToken);
        Assert.NotNull(cleanManifest);
        Assert.Equal(RunState.Succeeded, cleanManifest.State);
    }

    [Fact]
    public async Task AllTargetPreservesBootstrapStateAndRootApphost()
    {
        using var checkout = TemporaryCheckout.Create();
        var paths = new ArtifactPaths(checkout.Root);
        var store = new ArtifactRunStore(paths);
        CreateFile(paths.ArtifactRoot, "temp/output");
        string[] bootstrap = ["devops/staging/current/payload", "devops/host/devops.dll", "devops/bootstrap.json", "devops/temp/output"];
        foreach (string file in bootstrap)
            CreateFile(paths.ArtifactRoot, file);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.RootApphostPath)!);
        await File.WriteAllTextAsync(paths.RootApphostPath, "managed apphost", TestContext.Current.CancellationToken);

        var result = await new CleanService(paths, store).CleanAsync(
            new CleanRequest { Checkout = checkout.Identity, Target = "all" }, TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.False(File.Exists(Path.Combine(paths.ArtifactRoot, "temp", "output")));
        Assert.All(bootstrap, file => Assert.True(File.Exists(Path.Combine(paths.ArtifactRoot, file)), file));
        Assert.Equal("managed apphost", await File.ReadAllTextAsync(paths.RootApphostPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AllTargetPreservesActiveRunsInEverySupportedCategory()
    {
        using var checkout = TemporaryCheckout.Create();
        var paths = new ArtifactPaths(checkout.Root);
        var manifests = new List<string>();
        foreach (var categoryDescriptor in ArtifactPaths.RunCategories)
        {
            var category = categoryDescriptor.Id;
            var run = await new ArtifactRunStore(paths, runCategory: category).StartAsync(category,
                cancellationToken: TestContext.Current.CancellationToken);
            manifests.Add(Path.Combine(paths.GetRunDirectory(category, run.RunId), "run.json"));
        }

        var contents = manifests.ToDictionary(static path => path, static path => File.ReadAllText(path));
        var result = await new CleanService(paths, new ArtifactRunStore(paths)).CleanAsync(
            new CleanRequest { Checkout = checkout.Identity, Target = "all" }, TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.All(contents, entry => Assert.Equal(entry.Value, File.ReadAllText(entry.Key)));
    }

    [Fact]
    public void RunCategoryCataloguePreservesStableNamesAndDistribution()
    {
        Assert.Equal(
            ["build", "test", "coverage", "benchmark", "lab", "diagnostics", "report", "package", "distribution", "docs", "data", "dataforge", "server"],
            ArtifactPaths.RunCategories.Select(static category => category.Id));
    }

    [Fact]
    public async Task RejectsUnknownTargetBeforeCreatingRunOrDeletingFiles()
    {
        using var checkout = TemporaryCheckout.Create();
        var paths = new ArtifactPaths(checkout.Root);
        var sentinel = CreateFile(paths.ArtifactRoot, "docs/keep.txt");
        var store = new ArtifactRunStore(paths);

        var result = await new CleanService(paths, store).CleanAsync(
            new CleanRequest { Checkout = checkout.Identity, Target = "../docs" }, TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.ValidationFailure, result.CommandResult.Outcome);
        Assert.True(File.Exists(sentinel));
        Assert.False(Directory.Exists(paths.BuildRunRoot));
    }

    [Fact]
    public async Task RejectsTargetLinkToOutsideCheckoutWithoutFollowingIt()
    {
        using var checkout = TemporaryCheckout.Create();
        using var external = TemporaryCheckout.Create();
        var paths = new ArtifactPaths(checkout.Root);
        var externalSentinel = CreateFile(external.Root, "outside/keep.txt");
        Directory.CreateDirectory(paths.ArtifactRoot);
        Directory.CreateSymbolicLink(Path.Combine(paths.ArtifactRoot, "docs"), Path.Combine(external.Root, "outside"));

        var result = await new CleanService(paths, new ArtifactRunStore(paths)).CleanAsync(
            new CleanRequest { Checkout = checkout.Identity, Target = "docs" }, TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.ValidationFailure, result.CommandResult.Outcome);
        Assert.True(File.Exists(externalSentinel));
    }

    [Fact]
    public async Task DeletionFailureIsReportedAndRunIsNotMarkedSuccessful()
    {
        using var checkout = TemporaryCheckout.Create();
        var paths = new ArtifactPaths(checkout.Root);
        var failing = CreateFile(paths.ArtifactRoot, "docs/fail.txt");
        var store = new ArtifactRunStore(paths);
        var service = new CleanService(paths, store, new FailingDeleter(failing));

        var result = await service.CleanAsync(new CleanRequest { Checkout = checkout.Identity, Target = "docs" }, TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.InfrastructureFailure, result.CommandResult.Outcome);
        Assert.Contains("injected deletion failure", result.CommandResult.Details, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(failing));
        Assert.Equal(RunState.Failed, result.Manifest!.State);
    }

    private static string CreateFile(string root, string relative)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
        return path;
    }

    private sealed class FailingDeleter(string failingPath) : IArtifactPathDeleter
    {
        public void DeleteFile(string path)
        {
            if (Path.GetFullPath(path) == Path.GetFullPath(failingPath))
            {
                throw new IOException("Injected deletion failure.");
            }

            File.Delete(path);
        }

        public void DeleteDirectory(string path) => Directory.Delete(path);
    }

    private sealed class TemporaryCheckout : IDisposable
    {
        internal TemporaryCheckout(string root)
        {
            Root = root;
            Identity = new CheckoutIdentity(root, Path.Combine(root, ".git"), CheckoutGitMarkerKind.Directory);
        }

        public string Root { get; }

        public CheckoutIdentity Identity { get; }

        public static TemporaryCheckout Create()
        {
            var root = RepositoryTemporaryStorage.NewPath("devops-tests", "DevOps clean checkout ");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            Directory.CreateDirectory(Path.Combine(root, "src"));
            File.WriteAllText(Path.Combine(root, "global.json"), "{}");
            File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(root, "src", "Rowles.LeanCorpus.slnx"), "<Solution />");
            return new TemporaryCheckout(root);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
