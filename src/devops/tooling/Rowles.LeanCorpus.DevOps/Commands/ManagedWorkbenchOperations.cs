using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed record WorkbenchRun(string Category, string Directory, RunManifest Manifest);

internal interface IWorkbenchOperations
{
    int RunCommand(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

    string ReadRepositoryMetadata(CancellationToken cancellationToken);

    IReadOnlyList<WorkbenchRun> ReadRecentRuns();
}

internal sealed class ManagedWorkbenchOperations(
    Func<CancellationToken, ICommandHandler> commandHandlerFactory,
    CheckoutIdentity checkout,
    TextWriter output,
    TextWriter error) : IWorkbenchOperations
{
    public int RunCommand(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var commandHandler = commandHandlerFactory(cancellationToken);
        return CommandLineApplication.Run(
            ["--repo", checkout.RepositoryRoot, .. arguments], output, error, commandHandler, cancellationToken);
    }

    public string ReadRepositoryMetadata(CancellationToken cancellationToken)
    {
        var temporary = new DirectoryInfo(new ArtifactPaths(checkout.RepositoryRoot).CreateTemporaryDirectory("workbench-status-"));
        try
        {
            var processRunner = new ProcessRunner();
            var provenance = new GitRepositoryProvenanceReader(processRunner)
                .ReadAsync(checkout, temporary.FullName, cancellationToken).GetAwaiter().GetResult();
            var sdk = new DotNetSdkResolver(processRunner)
                .ResolveAsync(checkout, temporary.FullName, cancellationToken).GetAwaiter().GetResult();
            string configurationStatus;
            try
            {
                _ = new ConfigurationLoader(checkout.RepositoryRoot).Load();
                configurationStatus = "valid";
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {
                configurationStatus = $"unavailable ({exception.Message})";
            }

            string branch = provenance.Outcome == OutcomeKind.Success ? provenance.Branch ?? "unknown" : $"unavailable ({provenance.Failure})";
            string commit = provenance.Outcome == OutcomeKind.Success ? provenance.Commit ?? "unknown" : "unknown";
            if (commit.Length > 8)
                commit = commit[..8];
            string dirty = provenance.Outcome == OutcomeKind.Success ? provenance.Dirty ? "yes" : "no" : "unknown";
            string requestedSdk = sdk.RequestedVersion ?? "unknown";
            string selectedSdk = sdk.Outcome == OutcomeKind.Success ? sdk.SelectedVersion ?? "unknown" : $"unavailable ({sdk.Failure})";
            string sdkRollForward = sdk.RollForward ?? "default";
            return $"Branch: {branch}\nCommit: {commit}\nDirty: {dirty}\nSDK requested: {requestedSdk}\nSDK selected: {selectedSdk}\nSDK roll-forward: {sdkRollForward}\nConfiguration: {configurationStatus}";
        }
        finally
        {
            try { Directory.Delete(temporary.FullName, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    public IReadOnlyList<WorkbenchRun> ReadRecentRuns()
    {
        var paths = new ArtifactPaths(checkout.RepositoryRoot);
        var candidates = new List<(string Category, Guid RunId, DateTime ModifiedUtc)>();
        foreach (var categoryDescriptor in ArtifactPaths.RunCategories)
        {
            var category = categoryDescriptor.Id;
            var root = paths.GetRunRoot(category);
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                if (!Guid.TryParse(Path.GetFileName(directory), out var runId))
                {
                    continue;
                }

                var runPath = Path.Combine(directory, "run.json");
                var manifestPath = File.Exists(runPath) ? runPath : Path.Combine(directory, "manifest.json");
                if (File.Exists(manifestPath))
                {
                    candidates.Add((category, runId, File.GetLastWriteTimeUtc(manifestPath)));
                }
            }
        }

        var runs = new List<WorkbenchRun>();
        foreach (var candidate in candidates
                     .OrderByDescending(static item => item.ModifiedUtc)
                     .Take(40))
        {
            var store = new ArtifactRunStore(paths, runCategory: candidate.Category);
            var manifest = store.ReadAsync(candidate.RunId).GetAwaiter().GetResult();
            if (manifest is not null)
            {
                runs.Add(new WorkbenchRun(candidate.Category,
                    paths.GetRunDirectory(candidate.Category, candidate.RunId), manifest));
            }
        }

        return runs.OrderByDescending(static run => run.Manifest.StartedUtc).ToArray();
    }
}
