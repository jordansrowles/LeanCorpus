using System.Xml;
using System.Xml.Linq;

namespace Rowles.LeanCorpus.DevOps.Testing;

/// <summary>
/// Counts the analysis source once in a coverage report. It is compiled into both Rowles.Text and
/// Rowles.LeanCorpus, so a report by assembly would list every class twice, each with only the
/// tests that ran against that copy.
/// </summary>
internal static class SharedSourceCoverage
{
    private const string SharedSource = "src/core/Rowles.Text/";
    private const string IncludingAssembly = "Rowles.LeanCorpus";
    private const string OwningAssembly = "Rowles.Text";

    /// <summary>
    /// Returns the reports to read. A report with shared source in the engine is replaced by a copy
    /// in <paramref name="outputDirectory"/> that lists it under Rowles.Text; the original is not changed.
    /// </summary>
    internal static string[] Attribute(IReadOnlyList<string> coverageFiles, string outputDirectory)
    {
        var files = new string[coverageFiles.Count];
        for (var index = 0; index < files.Length; index++)
        {
            files[index] = coverageFiles[index];
            var report = Load(coverageFiles[index]);
            if (!MoveSharedClasses(report))
                continue;

            Directory.CreateDirectory(outputDirectory);
            // Two targets can write the same file name, so the position keeps the copies apart.
            files[index] = Path.Combine(outputDirectory, $"{index}-{Path.GetFileName(coverageFiles[index])}");
            report.Save(files[index]);
        }
        return files;
    }

    private static XDocument Load(string path)
    {
        try
        {
            return XDocument.Load(path);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException($"Coverage report '{path}' is not valid XML: {exception.Message}", exception);
        }
    }

    private static bool MoveSharedClasses(XDocument report)
    {
        var packages = report.Root?.Element("packages");
        if (packages is null)
            return false;

        // File names are relative to a source directory that the report lists by itself.
        string[] roots = ["", .. report.Root!.Elements("sources").Elements("source").Select(static source => source.Value.Trim() + "/")];
        var shared = packages.Elements("package")
            .Where(static package => (string?)package.Attribute("name") == IncludingAssembly)
            .Elements("classes").Elements("class")
            .Where(type => IsShared(roots, (string?)type.Attribute("filename")))
            .ToArray();
        if (shared.Length == 0)
            return false;

        var owner = packages.Elements("package")
            .FirstOrDefault(static package => (string?)package.Attribute("name") == OwningAssembly);
        if (owner is null)
        {
            owner = new XElement("package", new XAttribute("name", OwningAssembly), new XElement("classes"));
            packages.Add(owner);
        }

        foreach (var type in shared)
            type.Remove();
        owner.Element("classes")!.Add(shared);
        return true;
    }

    private static bool IsShared(string[] roots, string? fileName)
        => fileName is not null && Array.Exists(roots, root => $"/{root}{fileName}".Replace('\\', '/')
            .Replace("//", "/", StringComparison.Ordinal).Contains($"/{SharedSource}", StringComparison.Ordinal));
}
