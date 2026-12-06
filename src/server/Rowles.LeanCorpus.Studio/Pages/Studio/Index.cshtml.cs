using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Studio.Pages.Studio;

/// <summary>Server overview.</summary>
public sealed class IndexModel(IHealthService health, IIndexService indices) : StudioPageModel
{
    /// <summary>Health, if readable.</summary>
    public HealthResponse? Health { get; private set; }

    /// <summary>Index count, if readable.</summary>
    public int? IndexCount { get; private set; }

    /// <summary>Total live documents across indices.</summary>
    public long DocumentCount { get; private set; }

    /// <summary>Loads the overview.</summary>
    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Health = (await health.GetHealthAsync(cancellationToken).ConfigureAwait(false)).Value;
        ServiceResult<IReadOnlyList<IndexSummary>> list = await indices.ListAsync(cancellationToken).ConfigureAwait(false);
        if (list.Value is { } summaries)
        {
            IndexCount = summaries.Count;
            DocumentCount = summaries.Sum(static summary => summary.DocumentCount);
        }
    }
}
