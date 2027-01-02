using System.Xml.Linq;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Testing;
using Rowles.LeanCorpus.DevOps.Tests.Snowball;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.DevOps.Tests.Testing;

public sealed class SharedSourceCoverageTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("devops-tests", "shared-source-");

    [Theory]
    [InlineData("home/jordan/src/core/Rowles.Text/Analysis/Stemmers/KStemmer.cs")]
    [InlineData("src/core/Rowles.Text/Analysis/Stemmers/KStemmer.cs")]
    [InlineData(@"C:\source\leancorpus\src\core\Rowles.Text\Analysis\Stemmers\KStemmer.cs")]
    public void AnalysisSourceInTheEngineIsListedUnderText(string sharedFile)
    {
        var original = Write("core.xml", ("Rowles.LeanCorpus", "KStemmer", sharedFile), ("Rowles.LeanCorpus", "IndexWriter", "src/core/Rowles.LeanCorpus/Index/IndexWriter.cs"));
        var before = File.ReadAllText(original);

        var result = Assert.Single(SharedSourceCoverage.Attribute([original], Path.Combine(_root, "merged")));

        Assert.Equal(["Rowles.LeanCorpus:IndexWriter", "Rowles.Text:KStemmer"], Classes(result));
        Assert.Equal("7", XDocument.Load(result).Descendants("line").First(line => line.Ancestors("class").Single().Attribute("name")!.Value == "KStemmer").Attribute("hits")!.Value);
        Assert.Equal(before, File.ReadAllText(original));
    }

    [Theory]
    [InlineData("/home/jordan/src/", "core/")]
    [InlineData("/home/jordan/src/core/", "")]
    [InlineData("/home/jordan", "src/core/")]
    [InlineData(@"C:\source\leancorpus\src\", @"core\")]
    public void FileNamesAreReadFromTheListedSourceDirectory(string source, string folder)
    {
        var original = Write("hosting.xml", ("Rowles.LeanCorpus", "KStemmer", folder + "Rowles.Text/Analysis/Stemmers/KStemmer.cs"),
            ("Rowles.LeanCorpus", "IndexWriter", folder + "Rowles.LeanCorpus/Index/IndexWriter.cs"));
        var report = XDocument.Load(original);
        report.Root!.AddFirst(new XElement("sources", new XElement("source", source), new XElement("source", "D:/other/")));
        report.Save(original);

        var result = Assert.Single(SharedSourceCoverage.Attribute([original], Path.Combine(_root, "merged")));

        Assert.Equal(["Rowles.LeanCorpus:IndexWriter", "Rowles.Text:KStemmer"], Classes(result));
    }

    [Fact]
    public void AnExistingTextAssemblyKeepsItsOwnClasses()
    {
        var original = Write("both.xml",
            ("Rowles.Text", "StopWords", "src/core/Rowles.Text/Analysis/StopWords.cs"),
            ("Rowles.LeanCorpus", "KStemmer", "src/core/Rowles.Text/Analysis/Stemmers/KStemmer.cs"));

        var result = Assert.Single(SharedSourceCoverage.Attribute([original], Path.Combine(_root, "merged")));

        Assert.Equal(["Rowles.Text:KStemmer", "Rowles.Text:StopWords"], Classes(result));
        Assert.Single(XDocument.Load(result).Descendants("package"), package => package.Attribute("name")!.Value == "Rowles.Text");
    }

    [Fact]
    public void ReportsWithoutSharedSourceAreUsedAsTheyAre()
    {
        var text = Write("text.xml", ("Rowles.Text", "KStemmer", "src/core/Rowles.Text/Analysis/Stemmers/KStemmer.cs"));
        var similar = Write("similar.xml", ("Rowles.LeanCorpus", "Other", "src/core/Rowles.Text.Extra/Other.cs"));
        var output = Path.Combine(_root, "merged");

        Assert.Equal([text, similar], SharedSourceCoverage.Attribute([text, similar], output));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void ADamagedReportIsNamedInTheError()
    {
        var damaged = Write("damaged.xml", ("Rowles.Text", "KStemmer", "src/core/Rowles.Text/KStemmer.cs"));
        File.WriteAllText(damaged, File.ReadAllText(damaged)[..40]);

        var error = Assert.Throws<InvalidDataException>(() => SharedSourceCoverage.Attribute([damaged], Path.Combine(_root, "merged")));

        Assert.Contains("damaged.xml", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsWithTheSameFileNameStayApart()
    {
        var first = Write(Path.Combine("a", "same.xml"), ("Rowles.LeanCorpus", "First", "src/core/Rowles.Text/First.cs"));
        var second = Write(Path.Combine("b", "same.xml"), ("Rowles.LeanCorpus", "Second", "src/core/Rowles.Text/Second.cs"));

        var results = SharedSourceCoverage.Attribute([first, second], Path.Combine(_root, "merged"));

        Assert.Equal(["Rowles.Text:First"], Classes(results[0]));
        Assert.Equal(["Rowles.Text:Second"], Classes(results[1]));
    }

    [Fact]
    public void TheCompleteReportMeasuresTextWithTheOtherPackages()
    {
        var suites = new ConfigurationLoader(SnowballTransformTests.FindRepositoryRoot()).Load().TestSuites;

        var targets = new TestTargetResolver(suites).Resolve(new TestTargetRequest
        {
            Suites = ["all"], Framework = "net10.0", FrameworkExplicit = true, CollectCoverage = true
        });

        Assert.Equal(["core", "hosting", "server-orchard", "sourcegen", "text"],
            targets.Select(target => target.Suite).Order(StringComparer.Ordinal));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string Write(string name, params (string Assembly, string Type, string File)[] classes)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        new XDocument(new XElement("coverage", new XElement("packages", classes.GroupBy(type => type.Assembly)
            .Select(assembly => new XElement("package", new XAttribute("name", assembly.Key), new XElement("classes",
                assembly.Select(type => new XElement("class", new XAttribute("name", type.Type), new XAttribute("filename", type.File),
                    new XElement("lines", new XElement("line", new XAttribute("number", 1), new XAttribute("hits", 7))))))))))).Save(path);
        return path;
    }

    private static string[] Classes(string path)
        => XDocument.Load(path).Descendants("class")
            .Select(type => $"{type.Ancestors("package").Single().Attribute("name")!.Value}:{type.Attribute("name")!.Value}")
            .Order(StringComparer.Ordinal).ToArray();
}
