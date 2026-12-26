using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Hosting;

/// <summary>A relative index path belongs to the directory that was current when the index was registered.</summary>
[Collection(nameof(SettingRouteTests.ProcessDefaultsCollection))]
public sealed class RelativeIndexPathTests : IDisposable
{
    private readonly RepositoryTemporaryDirectory _root = RepositoryTemporaryStorage.CreateDirectory("tests", "leancorpus-relative-");
    private readonly string _before = Environment.CurrentDirectory;

    public void Dispose()
    {
        Environment.CurrentDirectory = _before;
        _root.Dispose();
    }

    [Fact]
    public async Task ChangingTheCurrentDirectoryDoesNotMoveARegisteredIndex()
    {
        string first = Directory.CreateDirectory(Path.Combine(_root.Path, "first")).FullName;
        string second = Directory.CreateDirectory(Path.Combine(_root.Path, "second")).FullName;
        Environment.CurrentDirectory = first;
        await using var services = new ServiceCollection()
            .AddLeanCorpus(static indexes => indexes.Add("books", static index =>
            {
                index.Path = "books";
                index.Creation = LeanCorpusIndexCreation.OpenOrCreate;
            }))
            .BuildServiceProvider();

        Environment.CurrentDirectory = second;
        LeanCorpusIndexReference index = await services.GetRequiredService<ILeanCorpusIndexProvider>().AcquireAsync("books", TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(first, "books"), index.Path);
        Assert.Empty(Directory.GetFileSystemEntries(second));
    }
}
