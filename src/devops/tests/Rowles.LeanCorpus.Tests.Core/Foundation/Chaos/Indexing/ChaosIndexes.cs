using Rowles.LeanCorpus.Tests.Shared.Chaos.Tracing;

namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Indexing;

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
        new IndexWriterConfig
        {
            DurableCommits = durable,
            UseCompoundFile = compound,
            MergePolicy = NoMergePolicy.Instance,
            StoreTraceLevel = ChaosTrace.Verbose ? StoreTraceLevel.Checkpoints : StoreTraceLevel.Summary
        };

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
        return Hits(searcher, id);
    }

    internal static int Hits(IndexSearcher searcher, string id) =>
        searcher.Search(new TermQuery("id", id), 10, TestContext.Current.CancellationToken).TotalHits;
}
