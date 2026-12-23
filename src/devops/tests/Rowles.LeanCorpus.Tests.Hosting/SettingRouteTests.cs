using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.Configuration;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;
using Xunit;

namespace Rowles.LeanCorpus.Tests.Hosting;

/// <summary>
/// Gives each setting an unusual value, one at a time, through every way of setting it, and checks that this value
/// and nothing else changes in the finished configuration. The settings are found by reflection, so a new one is
/// tested without being listed here.
/// </summary>
[Collection(nameof(ProcessDefaultsCollection))]
public sealed class SettingRouteTests
{
    [CollectionDefinition(nameof(ProcessDefaultsCollection), DisableParallelization = true)]
    public sealed class ProcessDefaultsCollection;

    // Settings whose name differs between the route and the configuration it fills.
    private static readonly Dictionary<string, string[]> Targets = new(StringComparer.Ordinal)
    {
        ["IndexOpen.CompatibilityMode"] = ["Writer.CompatibilityMode", "Searcher.CompatibilityMode", "SearcherManager.CompatibilityMode"],
        ["Searcher.QueryCache.Enabled"] = ["Searcher.EnableQueryCache"],
        ["Searcher.QueryCache.MaxEntries"] = ["Searcher.QueryCacheMaxEntries"],
    };

    // Only one value is accepted, so there is no unusual value to send.
    private static readonly string[] FixedValue = ["Writer.VectorQuantisation"];

    // Set on the configuration object or for one search only.
    private static readonly string[] NoRoute =
    [
        "Search.Hnsw.TopK", // Belongs to one query.
        "Search.StreamResults", // Belongs to one search.
        "Searcher.MaxExactFacetBuckets",
        "Writer.AcceptAnalysisIdentityChanges", // A decision about one index, not a default.
        "Writer.StoreTraceLevel", // For investigating one writer.
    ];

    private static readonly string[] NoJsonRoute =
    [
        "Search.Timeout",
        "Searcher.CompatibilityMode",
        "SearcherManager.CompatibilityMode",
        "Writer.CompatibilityMode",
        "Writer.TrackSequenceNumbers", // Obsolete, removed in 5.0.
    ];

    [Fact(DisplayName = "Setting route: Each default set in code reaches the configuration, and only that one")]
    public void CodeDefaults_ReachTheConfiguration()
    {
        var before = Values(LeanCorpusConfigurationProfile.BuiltIn);
        CheckEach(typeof(LeanCorpusDefaultOptions), before, (path, value)
            => Values(LeanCorpusConfigurationProfile.Create(options => Set(options, path, value))));
    }

    [Fact(DisplayName = "Setting route: Each process-wide default reaches new configurations, and only that one")]
    public void ProcessDefaults_ReachTheConfiguration()
    {
        var before = ProcessValues();
        CheckEach(typeof(LeanCorpusDefaultOptions), before, (path, value) =>
        {
            LeanCorpusDefaults.Configure(options => Set(options, path, value));
            try { return ProcessValues(); }
            finally { LeanCorpusDefaults.Reset(); }
        });
    }

    [Theory(DisplayName = "Setting route: Each JSON setting reaches the configuration, and only that one")]
    [InlineData("Defaults")]
    [InlineData("Indices:one")]
    public void JsonSettings_ReachTheConfiguration(string section)
    {
        CheckEach(typeof(LeanCorpusIndexOptions), JsonValues(section, null, null), (path, value)
            => JsonValues(section, path, value));
    }

    [Fact(DisplayName = "Setting route: Every plain setting can be reached by code defaults and JSON, or is listed as set elsewhere")]
    public void EverySetting_HasBothRoutes()
    {
        string[] all = [.. Values(LeanCorpusConfigurationProfile.BuiltIn).Keys];
        string[] withoutCode = [.. all.Except(Reached(typeof(LeanCorpusDefaultOptions))).Order(StringComparer.Ordinal)];
        string[] withoutJson = [.. all.Except(Reached(typeof(LeanCorpusIndexOptions))).Order(StringComparer.Ordinal)];

        Assert.Equal(NoRoute.Order(StringComparer.Ordinal), withoutCode);
        Assert.Equal(NoRoute.Concat(NoJsonRoute).Order(StringComparer.Ordinal), withoutJson);
    }

    private static void CheckEach(
        Type root, Dictionary<string, object?> before, Func<string, object, Dictionary<string, object?>> apply)
    {
        var failures = new List<string>();
        int checkedSettings = 0;
        foreach (var (path, type) in Settings(root))
        {
            string name = Name(path);
            if (FixedValue.Contains(name))
                continue;
            string[] targets = Targets.GetValueOrDefault(name) ?? [name];
            if (!before.TryGetValue(targets[0], out object? original))
            {
                failures.Add($"{path} has no setting named {targets[0]}.");
                continue;
            }

            Exception? refusal = null;
            Dictionary<string, object?>? after = null;
            foreach (object value in UnusualValues(type, original))
            {
                try { after = apply(path, value); }
                catch (Exception exception) { refusal = exception; continue; }

                var changed = after.Where(pair => !Equals(pair.Value, before[pair.Key])).Select(static pair => pair.Key);
                if (!changed.Order().SequenceEqual(targets.Order()) || targets.Any(target => !Equals(after[target], value)))
                    failures.Add($"{path} = {value} changed [{string.Join(", ", changed.Select(key => $"{key} = {after[key]}"))}].");
                checkedSettings++;
                break;
            }

            if (after is null)
                failures.Add($"{path} accepted no value: {refusal?.Message}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Assert.True(checkedSettings >= 40, $"Only {checkedSettings} settings were checked.");
    }

    private static IEnumerable<object> UnusualValues(Type type, object? original)
    {
        if (type == typeof(bool))
            return [original is not true];
        if (type.IsEnum)
            return Enum.GetValuesAsUnderlyingType(type).Cast<object>().Select(value => Enum.ToObject(type, value)).Where(value => !Equals(value, original));
        if (type == typeof(string))
            return ["~~"];
        if (type == typeof(TimeSpan))
            return [TimeSpan.FromSeconds(77)];

        // Some settings must be a multiple of another number or stay within a range. The default can be no limit at all.
        double start = original is null ? 0 : Convert.ToDouble(original, CultureInfo.InvariantCulture);
        return new[] { start + 3, start + 1, start * 2, 7, 64 }.Where(static value => value < int.MaxValue)
            .Select(value => Convert.ChangeType(value, type, CultureInfo.InvariantCulture))
            .Where(value => !Equals(value, original));
    }

    /// <summary>The nullable properties of a route's types, with the path that reaches each.</summary>
    private static IEnumerable<(string Path, Type Type)> Settings(Type type, string prefix = "")
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            string path = prefix + property.Name;
            var plain = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (IsPlain(plain))
            {
                if (property.CanWrite && prefix.Length > 0)
                    yield return (path, plain);
            }
            else if (property.PropertyType.Namespace?.StartsWith("Rowles.LeanCorpus", StringComparison.Ordinal) == true && !property.PropertyType.IsInterface
                && (property.PropertyType.Name.EndsWith("Options", StringComparison.Ordinal)
                    || property.PropertyType.Name.EndsWith("Settings", StringComparison.Ordinal)))
            {
                foreach (var nested in Settings(property.PropertyType, path + "."))
                    yield return nested;
            }
        }
    }

    private static IEnumerable<string> Reached(Type root)
        => Settings(root).Select(static setting => Name(setting.Path)).SelectMany(static name => Targets.GetValueOrDefault(name) ?? [name]);

    /// <summary>The two routes use slightly different section names for the same thing.</summary>
    private static string Name(string path)
        => path.Replace("IndexWriter.", "Writer.", StringComparison.Ordinal).Replace("IndexSearcher.", "Searcher.", StringComparison.Ordinal);

    private static void Set(object target, string path, object value)
    {
        string[] steps = path.Split('.');
        foreach (string step in steps[..^1])
            target = target.GetType().GetProperty(step)!.GetValue(target)!;
        target.GetType().GetProperty(steps[^1])!.SetValue(target, value);
    }

    private static Dictionary<string, object?> JsonValues(string section, string? path, object? value)
    {
        var json = new Dictionary<string, string?> { ["LeanCorpus:Indices:one:Path"] = "data" };
        if (path is not null)
            json[$"LeanCorpus:{section}:{path.Replace('.', ':')}"] = Convert.ToString(value, CultureInfo.InvariantCulture);
        using var services = new ServiceCollection()
            .AddLeanCorpusOptions(new ConfigurationBuilder().AddInMemoryCollection(json).Build().GetSection("LeanCorpus"))
            .BuildServiceProvider();
        return Values(services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>().Get("one").CreateProfile());
    }

    private static Dictionary<string, object?> Values(LeanCorpusConfigurationProfile profile)
        => Values(profile.CreateWriterConfig(), profile.CreateSearcherConfig(), profile.CreateSearcherManagerConfig(),
            profile.CreateSearchOptions(), profile.CreateHnswSearchOptions(), profile.CreateJsonMappingOptions());

    private static Dictionary<string, object?> ProcessValues()
        => Values(new IndexWriterConfig(), new IndexSearcherConfig(), new SearcherManagerConfig(),
            new Rowles.LeanCorpus.Search.SearchOptions(), new Rowles.LeanCorpus.Search.HnswSearchOptions(),
            new Rowles.LeanCorpus.Document.Json.JsonMappingOptions());

    private static Dictionary<string, object?> Values(
        IndexWriterConfig writer, IndexSearcherConfig searcher, SearcherManagerConfig manager, object search, object hnsw, object mapping)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        Add("Writer", writer);
        Add("Writer.Hnsw", writer.HnswBuildConfig);
        Add("Searcher", searcher);
        Add("SearcherManager", manager);
        Add("Search", search);
        Add("Search.Hnsw", hnsw);
        Add("JsonMapping", mapping);
        return values;

        void Add(string prefix, object source)
        {
            foreach (var property in source.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.SetMethod is { IsPublic: true } && IsPlain(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType))
                    values.Add($"{prefix}.{property.Name}", property.GetValue(source));
            }
        }
    }

    private static bool IsPlain(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(TimeSpan);
}
