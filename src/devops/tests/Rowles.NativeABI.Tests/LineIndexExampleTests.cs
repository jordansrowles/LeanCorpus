using System.Diagnostics;

namespace Rowles.NativeABI.Tests;

/// <summary>Builds the example whose library has the attributes in its own source, and uses its C program.</summary>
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
            await Expect(program, folder, 1, "no match", "mixed.txt", "find", "three");
            await Expect(program, folder, 1, "must be less than or equal to", "mixed.txt", "5");
            await Expect(program, folder, 1, "Line 2 is not valid UTF-8. (status 100)", "invalid.txt", "2");
            await Expect(program, folder, 1, "(status 3)", "missing.txt");
        }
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
