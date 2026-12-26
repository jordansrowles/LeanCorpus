using System.Diagnostics;

namespace Rowles.NativeABI.Tests;

/// <summary>Finds the C and C++ compiler on Windows, where only a developer shell has it on the path.</summary>
internal static class WindowsCompiler
{
    private static readonly Lazy<bool> s_loaded = new(Load);

    /// <summary>Makes cl available to the processes this one starts. Does nothing on other systems.</summary>
    public static void Prepare()
    {
        if (OperatingSystem.IsWindows())
            _ = s_loaded.Value;
    }

    private static bool Load()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VCINSTALLDIR")))
            return true;

        string finder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio", "Installer", "vswhere.exe");
        Assert.True(File.Exists(finder), "Install Visual Studio with the C++ tools to run this test.");
        string studio = Read(finder, "-latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath").Trim();
        Assert.True(studio.Length > 0, "Add the C++ tools to Visual Studio to run this test.");

        string script = Path.Combine(studio, "VC", "Auxiliary", "Build", "vcvars64.bat");
        string shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        foreach (string line in Read(shell, $"/d /s /c \"\"{script}\" >nul && set\"").Split('\n', StringSplitOptions.TrimEntries))
        {
            // MSBuild would take the platform variable as the platform to build for.
            int separator = line.IndexOf('=');
            if (separator > 0 && !line.StartsWith("Platform=", StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable(line[..separator], line[(separator + 1)..]);
        }
        return true;
    }

    private static string Read(string command, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(command, arguments) { RedirectStandardOutput = true })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{command} exited with {process.ExitCode}\n{output}");
        return output;
    }
}
