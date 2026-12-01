using System.Reflection;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

/// <summary>
/// The span contract of LeanCorpus's two activity sources (ADR055): span names, tag keys and event
/// names follow one convention, spans are started only through named constants, and the documented
/// activity inventory matches the spans that exist.
/// </summary>
public sealed partial class ActivityContractTests
{
    private const string OperationalSourceType = "Rowles.LeanCorpus.Diagnostics.LeanCorpusActivitySource";
    private const string InvestigationSourceType = "Rowles.LeanCorpus.Diagnostics.FileSystemMeasurement";
    private const string InvestigationPrefix = "leancorpus.store.";

    private static readonly string InventoryPath =
        RepositoryPaths.FromRoot("docs", "content", "observability", "09-activity-inventory.md");

    private static readonly string CoreSourceRoot = RepositoryPaths.FromRoot("src", "core", "Rowles.LeanCorpus");

    [Fact]
    public void Span_names_follow_the_convention()
    {
        var failures = SpanNames(OperationalSourceType).Concat(SpanNames(InvestigationSourceType))
            .Where(static name => !SpanName().IsMatch(name));
        var misplaced = SpanNames(InvestigationSourceType)
            .Where(static name => !name.StartsWith(InvestigationPrefix, StringComparison.Ordinal));

        RuleAssert.Empty("Span names must be leancorpus.<search|index|store>[.<operation>]:", failures);
        RuleAssert.Empty($"Investigation spans must start with {InvestigationPrefix}:", misplaced);
    }

    [Fact]
    public void Spans_are_started_only_through_named_constants()
    {
        var failures = CoreSources()
            .SelectMany(static file => LiteralSpanStart().Matches(File.ReadAllText(file))
                .Select(match => $"{Path.GetRelativePath(RepositoryPaths.Root, file)}: {match.Value}"));

        RuleAssert.Empty("Start spans with a LeanCorpusActivitySource or FileSystemMeasurement constant, not a literal:", failures);
    }

    [Fact]
    public void Tag_keys_and_event_names_follow_the_convention()
    {
        var keys = new List<string>();
        var events = new List<string>();
        foreach (string file in CoreSources())
        {
            string text = File.ReadAllText(file);
            keys.AddRange(TagCall().Matches(text).Select(static match => match.Groups["key"].Value));
            foreach (Match collection in TagCollection().Matches(text))
                keys.AddRange(CollectionKey().Matches(collection.Groups["body"].Value).Select(static match => match.Groups["key"].Value));
            events.AddRange(EventName().Matches(text).Select(static match => match.Groups["name"].Value));
        }

        keys.AddRange(ConstantValues(InvestigationSourceType).Where(static field => field.Name.EndsWith("Tag", StringComparison.Ordinal))
            .Select(static field => field.Value));

        RuleAssert.Empty(
            "Span and event tag keys need a search, index, store, packed_bkd, filesystem, operation or exception namespace:",
            keys.Where(static key => !TagKey().IsMatch(key)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        RuleAssert.Empty(
            "Event names need the same namespaces as tag keys:",
            events.Where(static name => !TagKey().IsMatch(name)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_documented_inventory_matches_the_spans()
    {
        var spans = SpanNames(OperationalSourceType).Concat(SpanNames(InvestigationSourceType))
            .ToHashSet(StringComparer.Ordinal);
        var documented = InventoryRow().Matches(File.ReadAllText(InventoryPath))
            .Select(static match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.Ordinal);

        RuleAssert.Empty("Spans missing from the observability activity inventory:", spans.Except(documented).Order(StringComparer.Ordinal));
        RuleAssert.Empty("Inventory entries naming no span:", documented.Except(spans).Order(StringComparer.Ordinal));
    }

    private static IEnumerable<string> SpanNames(string typeName) => ConstantValues(typeName)
        .Select(static field => field.Value)
        .Where(static value => value.StartsWith("leancorpus.", StringComparison.Ordinal) &&
            !string.Equals(value, InvestigationPrefix, StringComparison.Ordinal));

    private static IEnumerable<(string Name, string Value)> ConstantValues(string typeName)
    {
        var type = ArchitectureContext.CoreAssembly.GetType(typeName, throwOnError: true)!;
        return type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(static field => field is { IsLiteral: true } && field.FieldType == typeof(string))
            .Select(static field => (field.Name, (string)field.GetRawConstantValue()!));
    }

    private static IEnumerable<string> CoreSources()
    {
        string separator = Path.DirectorySeparatorChar.ToString();
        return Directory.EnumerateFiles(CoreSourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) &&
                !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
    }

    [GeneratedRegex(@"^leancorpus\.(search|index|store)(\.[a-z0-9_]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SpanName();

    [GeneratedRegex(@"^(search|index|store|packed_bkd|filesystem|operation|exception)(\.[a-z0-9_]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex TagKey();

    [GeneratedRegex(@"(StartActivity|FileSystemMeasurement\.(Start|Record))\(\s*""[^""]*""", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralSpanStart();

    [GeneratedRegex(@"(SetTag|AddTag|GetTagItem)\(\s*""(?<key>[^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex TagCall();

    [GeneratedRegex(@"ActivityTagsCollection\s*\{(?<body>.*?)\}\s*\)", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TagCollection();

    [GeneratedRegex(@"\{\s*""(?<key>[^""]+)""\s*,", RegexOptions.CultureInvariant)]
    private static partial Regex CollectionKey();

    [GeneratedRegex(@"ActivityEvent\(\s*""(?<name>[^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex EventName();

    [GeneratedRegex(@"^\| `(?<name>leancorpus\.[a-z0-9_.]+)` \|", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex InventoryRow();
}
