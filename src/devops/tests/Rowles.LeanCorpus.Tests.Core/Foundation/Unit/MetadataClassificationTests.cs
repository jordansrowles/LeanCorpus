using System.Reflection;
using System.Text.RegularExpressions;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Tests.Metadata;

namespace Rowles.LeanCorpus.Tests.Core.Foundation.Unit;

[Category(TestCategory.Unit)]
[Area(TestArea.Foundation)]
public sealed class MetadataClassificationTests
{
    private static readonly Type[] TestMethodAttributeTypes =
    [
        typeof(FactAttribute),
        typeof(TheoryAttribute)
    ];

    [Fact]
    public void Every_test_class_has_exactly_one_category_and_at_least_one_area()
    {
        var offenders = new List<string>();
        foreach (var type in typeof(MetadataClassificationTests).Assembly.GetTypes())
        {
            if (!HasTestMethod(type))
                continue;

            int categoryCount = type.GetCustomAttributes<CategoryAttribute>().Count();
            int areaCount = type.GetCustomAttributes<AreaAttribute>().Count();

            if (categoryCount != 1 || areaCount < 1)
                offenders.Add($"{type.FullName}: Category={categoryCount}, Area={areaCount}");
        }

        Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    public void Area_and_category_enums_cover_only_declared_values()
    {
        Assert.True(Enum.GetValues<TestCategory>().All(static c => c is TestCategory.Unit or TestCategory.Integration or TestCategory.Chaos));
        Assert.True(Enum.GetValues<TestArea>().All(static a => a is
            TestArea.Foundation or TestArea.CodecKit or TestArea.Diagnostics or TestArea.Document or
            TestArea.Index or TestArea.Linq or TestArea.Mapping or TestArea.Search or
            TestArea.Serialisation or TestArea.Store or TestArea.TextIntegration or TestArea.Util or
            TestArea.Analysers or TestArea.Filters or TestArea.Stemmers or TestArea.Tokenisers or
            TestArea.Dictionaries or TestArea.Languages or TestArea.Server or TestArea.Orchard or
            TestArea.Functional or TestArea.Performance));
    }

    [Fact]
    public void Property_tests_are_classified_by_technique()
    {
        var types = typeof(MetadataClassificationTests).Assembly.GetTypes();
        var propertyTests = types.Where(static type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Any(static method => method.IsDefined(typeof(PropertyAttribute), inherit: true))).ToArray();
        var stateMachines = types.Where(static type => type.Name.EndsWith("StateMachineTests", StringComparison.Ordinal)).ToArray();
        Assert.True(propertyTests.Length > 5 && stateMachines.Length > 0, "The search for property and state machine tests found too few.");

        var offenders = Missing(propertyTests, TestTechnique.PropertyBased).Concat(Missing(stateMachines, TestTechnique.StateMachine)).ToArray();
        Assert.True(offenders.Length == 0, string.Join(Environment.NewLine, offenders));

        static IEnumerable<string> Missing(Type[] types, TestTechnique technique) => types
            .Where(type => type.GetCustomAttributes<TechniqueAttribute>().All(attribute => attribute.Technique != technique))
            .Select(type => $"{type.FullName}: missing Technique={technique}.");
    }

    [Fact]
    public void Test_namespace_primary_area_and_category_match_its_metadata()
    {
        var offenders = new List<string>();
        foreach (var type in typeof(MetadataClassificationTests).Assembly.GetTypes())
        {
            if (!HasTestMethod(type))
                continue;

            string? sourcePath = FindSourcePath(type);
            if (sourcePath is null)
            {
                offenders.Add($"{type.FullName}: source file could not be resolved.");
                continue;
            }

            var segments = Path.GetRelativePath(GetProjectDirectory(), sourcePath).Split(Path.DirectorySeparatorChar);
            bool platformIntegration = segments.Length >= 3 &&
                segments[0] == "Platform" && segments[1] == "Integration";
            TestArea expectedArea = default;
            bool hasExpectedArea = !platformIntegration && segments.Length >= 2 &&
                Enum.TryParse(segments[0], ignoreCase: false, out expectedArea);
            bool hasExpectedCategory = platformIntegration
                ? true
                : segments.Length >= 2 && Enum.TryParse(segments[1], ignoreCase: false, out TestCategory _);
            if (!hasExpectedArea && !platformIntegration || !hasExpectedCategory)
            {
                offenders.Add($"{type.FullName}: source path must start with Area/Category.");
                continue;
            }

            var actualCategory = type.GetCustomAttribute<CategoryAttribute>()?.Category;
            var actualAreas = type.GetCustomAttributes<AreaAttribute>().Select(static attribute => attribute.Area);
            TestCategory? expectedCategory = platformIntegration ? TestCategory.Integration : Enum.Parse<TestCategory>(segments[1], ignoreCase: false);
            if (actualCategory != expectedCategory || (!platformIntegration && !actualAreas.Contains(expectedArea)))
                offenders.Add(platformIntegration
                    ? $"{type.FullName}: expected Category=Integration from the Platform/Integration source path."
                    : $"{type.FullName}: expected Category={expectedCategory}, Area={expectedArea} from source path.");
        }

        Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders));
    }

    private static bool HasTestMethod(Type type)
    {
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
        {
            if (method.GetCustomAttributes(inherit: true).Any(a => TestMethodAttributeTypes.Any(t => t.IsInstanceOfType(a))))
                return true;
        }
        return false;
    }

    private static string? FindSourcePath(Type type)
    {
        string projectDirectory = GetProjectDirectory();
        return Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                  !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains($"namespace {type.Namespace}", StringComparison.Ordinal) &&
                           Regex.IsMatch(File.ReadAllText(path), $@"\bclass\s+{Regex.Escape(type.Name)}\b"))
            .SingleOrDefault();
    }

    private static string GetProjectDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !(File.Exists(Path.Combine(directory.FullName, "global.json")) &&
               File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")) &&
               File.Exists(Path.Combine(directory.FullName, "src", "Rowles.LeanCorpus.slnx"))))
            directory = directory.Parent;

        return directory is null
            ? throw new InvalidOperationException("Could not find the LeanCorpus repository root.")
            : Path.Combine(directory.FullName, "src", "devops", "tests", "Rowles.LeanCorpus.Tests.Core");
    }
}
