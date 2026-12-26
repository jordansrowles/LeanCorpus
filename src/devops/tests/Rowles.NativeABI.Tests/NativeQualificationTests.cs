namespace Rowles.NativeABI.Tests;

public sealed class NativeQualificationTests
{
    [Fact(Explicit = true)]
    public async Task PublishedLibrariesServeCompiledClients()
    {
        const string project = "src/devops/tests/Rowles.NativeABI.Tests.Zoo";
        var build = new NativeBuild();
        string zoo = Path.Combine(build.Root, project);
        var cancellation = TestContext.Current.CancellationToken;

        var first = await build.Publish(project, "zoo", "Original", "-p:ZooRevision=Original");
        string source = Path.Combine(zoo, "contracts.c");
        string client = await build.Compile(first, source, cpp: false);
        await build.Run(build.Output, client);
        await build.Run(build.Output, await build.Compile(first, source, cpp: true));

        // A client that was compiled against the first revision runs against the second without a rebuild.
        var second = await build.Publish(project, "zoo", "Next", "-p:ZooRevision=Next");
        string original = Path.GetDirectoryName(first)!, next = Path.GetDirectoryName(second)!;
        Assert.NotEqual(await File.ReadAllTextAsync(Path.Combine(original, "review.tsv"), cancellation),
            await File.ReadAllTextAsync(Path.Combine(next, "review.tsv"), cancellation));
        string moved = Path.Combine(next, Path.GetFileName(client));
        File.Copy(client, moved);
        await build.Run(next, moved);
        await build.Run(next, NativeBuild.Python, "-B", Path.Combine(zoo, "test.py"), first, second);
    }
}
