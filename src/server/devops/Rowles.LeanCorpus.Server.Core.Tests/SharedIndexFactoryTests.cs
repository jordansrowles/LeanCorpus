using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.DependencyInjection.Internal;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

/// <summary>The server opens its indexes through a shared factory and applies the configured engine settings.</summary>
[Trait("Area", "Server")]
public sealed class SharedIndexFactoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ServerIndexesUseTheEngineProfileAndStayOwnedByTheSharedFactory()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "server-shared-factory-");
        await using LeanCorpusIndexRegistry indexes = new(new LeanCorpusIndexCollection());
        try
        {
            ServerCoreOptions options = new()
            {
                DataRoot = root,
                EngineProfile = LeanCorpusConfigurationProfile.BuiltIn.With(static engine =>
                {
                    engine.IndexWriter.RamBufferSizeMB = 48;
                    // Server-owned settings are applied after the profile, so this is overridden.
                    engine.IndexWriter.TrackSequenceNumbers = false;
                }),
            };
            string path;
            await using (LocalServerCoreScope scope = new(await LocalServerCore.OpenAsync(options, ServerPortSet.Community, indexes, Ct)))
            {
                Assert.True((await scope.Server.CreateAsync(new CreateIndexRequest(
                    "books",
                    new IndexSchema([new IndexFieldDefinition("content", IndexFieldType.Text, true, true)], new Dictionary<string, AnalysisDefinition>()),
                    new IndexTopologySettings(1, 0),
                    new MutableIndexSettings(null, null, "content", null)), Ct)).IsSuccess);
                LocalIndexHandle handle = scope.Server.GetHandleForTesting("books")!;
                path = handle.Runtime.Path;
                Assert.Equal(48, handle.Runtime.Writer.Config.RamBufferSizeMB);
                Assert.True(handle.Runtime.Writer.Config.TrackSequenceNumbers);

                // The directory belongs to the server's open index, so nothing else can open it through the factory.
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await indexes.OpenAsync(
                    new LeanCorpusIndexDefinition("intruder") { Path = path, Creation = LeanCorpusIndexCreation.OpenDirectory }, Ct));
            }

            // Disposing the server closed its indexes, so the directory can be opened again.
            LeanCorpusIndexReference reopened = await indexes.OpenAsync(
                new LeanCorpusIndexDefinition("reader") { Path = path, Mode = LeanCorpusIndexOpenMode.ReadOnly, Creation = LeanCorpusIndexCreation.OpenDirectory }, Ct);
            Assert.Equal(LeanCorpusIndexState.Open, reopened.GetDiagnostics().State);
            await indexes.CloseAsync(path, Ct);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
