using System.Diagnostics;
using Rowles.LeanCorpus.Diagnostics;

namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>Small helpers for building and inspecting chaos index fixtures.</summary>
internal static class ChaosIndexes
{
    internal static void Add(IndexWriter writer, string id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id, true));
        document.Add(new TextField("body", $"chaos {id}", true));
        writer.AddDocument(document);
    }

    internal static IndexWriterConfig Config(bool durable = true, bool compound = false) =>
        ChaosEvidence.Configure(new IndexWriterConfig
        {
            DurableCommits = durable,
            UseCompoundFile = compound,
            MergePolicy = NoMergePolicy.Instance
        });

    /// <summary>Creates an index whose committed generation contains each identifier in its own segment.</summary>
    internal static int Create(string root, IndexWriterConfig config, params string[] ids)
    {
        using var writer = new IndexWriter(new MMapDirectory(root), config);
        foreach (string id in ids)
        {
            Add(writer, id);
            writer.Commit();
        }
        return writer.CurrentCommitGeneration;
    }

    /// <summary>Reads the generation recovery would select, without cleaning up.</summary>
    internal static int Generation(string root) =>
        IndexRecovery.RecoverLatestCommit(root, cleanupOrphans: false)?.Generation ?? 0;

    internal static int Hits(string root, string id)
    {
        if (Generation(root) == 0)
            return 0;
        using var searcher = new IndexSearcher(new MMapDirectory(root));
        return searcher.Search(new TermQuery("id", id), 10, TestContext.Current.CancellationToken).TotalHits;
    }

    /// <summary>Captures the recovery activity and its rejection events for one recovery call.</summary>
    internal static RecoveryRecord Recover(string root, Func<string, object?> recover)
    {
        using var source = new ActivitySource("Rowles.LeanCorpus.Tests.Chaos");
        Activity? recovery = null;
        Activity? parent = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate.Name is "Rowles.LeanCorpus" or "Rowles.LeanCorpus.Tests.Chaos",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == LeanCorpusActivitySource.Recovery && parent is not null &&
                    activity.ParentSpanId == parent.SpanId)
                    recovery = activity;
            }
        };
        ActivitySource.AddActivityListener(listener);
        using (parent = source.StartActivity("chaos-recovery"))
            recover(root);
        if (recovery is null)
            throw new InvalidOperationException("Recovery did not report an activity.");
        var rejections = recovery.Events.Where(item => item.Name == "index.recovery.commit_rejected")
            .Select(item => item.Tags.ToDictionary(tag => tag.Key, tag => tag.Value))
            .Select(tags => new Rejection(Convert.ToInt32(tags["index.commit_generation"], System.Globalization.CultureInfo.InvariantCulture),
                (string)tags["index.recovery.reason"]!, tags["index.file_name"] as string))
            .ToArray();
        return new(recovery.GetTagItem("index.recovery.outcome") as string,
            recovery.GetTagItem("index.commit_generation") is { } generation ? Convert.ToInt32(generation, System.Globalization.CultureInfo.InvariantCulture) : 0,
            rejections);
    }

    internal sealed record Rejection(int Generation, string Reason, string? FileName);

    internal sealed record RecoveryRecord(string? Outcome, int Generation, Rejection[] Rejections)
    {
        public override string ToString() =>
            $"{Outcome} generation {Generation}; rejected [{string.Join(", ", Rejections.Select(item => $"{item.Generation}:{item.Reason}:{item.FileName}"))}]";
    }
}
