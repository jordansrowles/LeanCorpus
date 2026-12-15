using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class ManagedCommandHandler
{
    public int CiPlan(CiPlanOptions options)
    {
        using var cancellation = CreateCancellationSource();
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } stale) return stale;
            string root = checkout.RepositoryRoot;
            var configuration = new ConfigurationLoader(root).Load();
            var source = new AffectedSelectionService(new ProcessRunner());
            var change = source.CompareAsync(root, options.Base, options.Head, cancellation.Token).GetAwaiter().GetResult();
            var plan = CiPlanner.Create(configuration, change.Paths, options.Profile);
            plan["base"] = change.Base;
            plan["head"] = change.Head;
            plan["mergeBase"] = change.MergeBase;
            plan["testedCommit"] = change.Checkout;
            plan["range"] = $"{change.MergeBase}..{change.Head}";
            output.WriteLine(plan.ToJsonString());
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return _renderer.Render(new(OutcomeKind.Cancelled, "CI planning cancelled."), output, error); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        { return _renderer.Render(new(OutcomeKind.ValidationFailure, ex.Message), output, error); }
    }
}
