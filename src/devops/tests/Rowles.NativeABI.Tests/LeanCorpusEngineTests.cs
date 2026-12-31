using System.Globalization;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Parsing;

namespace Rowles.NativeABI.Tests;

/// <summary>Generates a C API for all of LeanCorpus and uses the engine through it.</summary>
[Collection("Native publishing")]
public sealed class LeanCorpusEngineTests
{
    [Fact(Explicit = true)]
    public async Task WholeEngineWorksThroughItsGeneratedApi()
    {
        const string project = "src/native/Rowles.LeanCorpus.Native";
        var build = new NativeBuild();
        string library = await build.Publish(project, "leancorpus_native", "LeanCorpus");
        string header = Path.ChangeExtension(Path.Combine(Path.GetDirectoryName(library)!, "leancorpus_native"), ".h");
        string tests = Path.Combine(build.Root, project, "tests");
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(build.Output, name)).FullName;
        Task<string> Python(string script, params string[] arguments) =>
            build.Run(build.Output, NativeBuild.Python, ["-B", Path.Combine(tests, script), library, header, .. arguments]);
        async Task Client(bool cpp) =>
            await build.Run(build.Output, await build.Compile(library, Path.Combine(tests, "engine.c"), cpp), Folder(cpp ? "client-cpp" : "client-c"));

        string work = Folder("engine");
        await Task.WhenAll(
            Client(cpp: false), Client(cpp: true),
            Python("every_export.py", Path.Combine(build.Output, "every_export.log")),
            Python("engine.py", Path.Combine(build.Root, "docs/content"), work));
        await CompareWithManagedEngine(work);
    }

    /// <summary>Opens the index that the C API wrote and asks it the same questions.</summary>
    private static async Task CompareWithManagedEngine(string work)
    {
        await using var index = LeanCorpusIndexHandle.Open(Path.Combine(work, "index"), new LeanCorpusIndexOpenOptions { Mode = LeanCorpusIndexOpenMode.ReadOnly });
        using var lease = index.AcquireSearcher();
        var rows = await File.ReadAllLinesAsync(Path.Combine(work, "results.tsv"), TestContext.Current.CancellationToken);
        Assert.NotEmpty(rows);
        foreach (var row in rows)
        {
            var columns = row.Split('\t');
            var expected = lease.Searcher.Search(new QueryParser("body", new StandardAnalyser(), QueryParserOptions.Default).Parse(columns[0]), 50);
            var hits = columns[2].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(hit => hit.Split(':')).ToArray();
            Assert.Equal(expected.TotalHits, int.Parse(columns[1], CultureInfo.InvariantCulture));
            Assert.Equal(expected.ScoreDocs.Select(hit => hit.DocId), hits.Select(hit => int.Parse(hit[0], CultureInfo.InvariantCulture)));
            // The two compilers may round the last digits differently.
            Assert.All(expected.ScoreDocs.Zip(hits), pair =>
                Assert.Equal(pair.First.Score, float.Parse(pair.Second[1], CultureInfo.InvariantCulture), 1e-4f));
        }
    }
}
