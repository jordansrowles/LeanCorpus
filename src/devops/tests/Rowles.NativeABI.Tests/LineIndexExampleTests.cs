using System.Diagnostics;
using System.Text.Json;

namespace Rowles.NativeABI.Tests;

/// <summary>Builds the example whose library has the attributes in its own source, and uses its C program.</summary>
[Collection("Native publishing")]
public sealed class LineIndexExampleTests
{
    [Fact(Explicit = true)]
    public async Task ExampleProgramReadsLinesAndReportsErrors()
    {
        const string project = "src/examples/Rowles.NativeABI.Example.LineIndex";
        var build = new NativeBuild();
        string library = await build.Publish(project, "lines", "LineIndex");
        string source = Path.Combine(build.Root, project, "lines.c");
        string folder = Directory.CreateDirectory(Path.Combine(build.Output, "line-files")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "mixed.txt"), "one\r\ntwo\n\ncafé last"u8.ToArray(), TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(folder, "invalid.txt"), [.. "ok\n"u8, 0xFF, (byte)'\n'], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(folder, "empty.txt"), [], TestContext.Current.CancellationToken);

        foreach (bool cpp in new[] { false, true })
        {
            string program = await build.Compile(library, source, cpp);
            await Expect(program, folder, 0, "4 lines, 20 bytes, longest is line 4 with 10 bytes", "mixed.txt");
            await Expect(program, folder, 0, "0 lines, 0 bytes", "empty.txt");
            await Expect(program, folder, 0, "one", "mixed.txt", "1");
            await Expect(program, folder, 0, "café last", "mixed.txt", "4");
            await Expect(program, folder, 0, "2: two", "mixed.txt", "find", "tw");
            await Expect(program, folder, 0, "4: café last", "mixed.txt", "find", "a");
            await Expect(program, folder, 1, "no match", "mixed.txt", "find", "three");
            await Expect(program, folder, 1, "must be less than or equal to", "mixed.txt", "5");
            await Expect(program, folder, 1, "Line 2 is not valid UTF-8. (status 100)", "invalid.txt", "2");
            await Expect(program, folder, 1, "(status 3)", "missing.txt");
        }
    }

    /// <summary>A program that was built for one version of a library runs with the next one, without a rebuild.</summary>
    [Fact(Explicit = true)]
    public async Task ProgramWorksWithNewerLibrary()
    {
        const string example = "src/examples/Rowles.NativeABI.Example.LineIndex";
        var build = new NativeBuild();
        string[] operations = ["lines_file_open", "lines_file_get_line", "lines_file_find", "lines_file_summarise"];
        string first = await build.PublishLibrary(example, "lines", "First", operations);
        string header = Path.Combine(Path.GetDirectoryName(first)!, "lines.h");
        Assert.DoesNotContain("lines_file_get_ending", await File.ReadAllTextAsync(header, TestContext.Current.CancellationToken));
        string program = await build.Compile(first, Path.Combine(build.Root, example, "lines.c"), cpp: false);

        // The next version is a copy of the example whose summary has one more field.
        string next = Directory.CreateDirectory(Path.Combine(build.Output, "Rowles.NativeABI.Example.LineIndexNext")).FullName;
        foreach (string file in Directory.GetFiles(Path.Combine(build.Root, example)))
            File.Copy(file, Path.Combine(next, Path.GetFileName(file).Replace("LineIndex.csproj", "LineIndexNext.csproj", StringComparison.Ordinal)));
        // .NET leaves out source files below the artifacts folder unless a project names them.
        string copy = Path.Combine(next, "Rowles.NativeABI.Example.LineIndexNext.csproj");
        string settings = await File.ReadAllTextAsync(copy, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(copy, settings.Replace("</Project>", "<ItemGroup><Compile Include=\"*.cs\" /></ItemGroup></Project>", StringComparison.Ordinal), TestContext.Current.CancellationToken);
        string summary = Path.Combine(next, "LineSummary.cs");
        const string last = "public int LongestLineBytes;";
        string code = await File.ReadAllTextAsync(summary, TestContext.Current.CancellationToken);
        Assert.Contains(last, code, StringComparison.Ordinal);
        await File.WriteAllTextAsync(summary, code.Replace(last, last + " public long EmptyLines;", StringComparison.Ordinal), TestContext.Current.CancellationToken);
        string second = await build.PublishLibrary(next, "lines", "Next", operations);
        string directory = Path.GetDirectoryName(second)!;
        Assert.Contains("int64_t empty_lines;", await File.ReadAllTextAsync(Path.Combine(directory, "lines.h"), TestContext.Current.CancellationToken), StringComparison.Ordinal);

        string comparison = await build.Tool("diff", Path.Combine(build.Output, "First.lock"), Path.Combine(build.Output, "Next.lock"), "--json");
        using var result = JsonDocument.Parse(comparison);
        var change = Assert.Single(result.RootElement.GetProperty("changes").EnumerateArray());
        Assert.Equal("layout-review", change.GetProperty("Category").GetString());
        string contract = await build.Compile(second, Path.Combine(build.Root, "src/devops/tests/Rowles.NativeABI.Tests/contract.c"), cpp: false);
        string metadata = await build.Run(directory, contract);
        Assert.StartsWith("0.2.0 " + result.RootElement.GetProperty("NativeHash").GetString() + " ", metadata);
        Assert.False(string.IsNullOrWhiteSpace(metadata.Split(' ').Last()));

        string moved = Path.Combine(directory, Path.GetFileName(program));
        File.Copy(program, moved);
        await File.WriteAllTextAsync(Path.Combine(directory, "two.txt"), "one\nthree\n", TestContext.Current.CancellationToken);
        await Expect(moved, directory, 0, "2 lines, 10 bytes, longest is line 2 with 5 bytes", "two.txt");
        await Expect(moved, directory, 0, "2: three", "two.txt", "find", "ee");
    }

    private static async Task Expect(string program, string folder, int exitCode, string text, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            WorkingDirectory = folder, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        using var process = Process.Start(start)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw;
        }
        Assert.Contains(text, exitCode == 0 ? await stdout : await stderr);
        Assert.Equal(exitCode, process.ExitCode);
    }
}
