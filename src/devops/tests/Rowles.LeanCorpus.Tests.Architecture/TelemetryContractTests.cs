using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

/// <summary>
/// The instrument contract of the <c>Rowles.LeanCorpus</c> meter (ADR055): names, units and
/// descriptions are well formed, a name never means two different instruments, and the documented
/// inventory matches the instruments that exist.
/// </summary>
public sealed partial class TelemetryContractTests
{
    private const string MeterName = "Rowles.LeanCorpus";
    private static readonly string InventoryPath =
        RepositoryPaths.FromRoot(".config", "devops", "telemetry-contract.json");

    [Fact]
    public void Instruments_have_well_formed_names_units_and_descriptions()
    {
        var failures = PublishedInstruments()
            .Where(static instrument =>
                !InstrumentName().IsMatch(instrument.Name) ||
                string.IsNullOrWhiteSpace(instrument.Unit) ||
                string.IsNullOrWhiteSpace(instrument.Description))
            .Select(static instrument => $"{instrument.Name} (unit '{instrument.Unit}', description '{instrument.Description}')")
            .Distinct(StringComparer.Ordinal);

        RuleAssert.Empty("Instruments need a lower-case dotted leancorpus.* name, a unit and a description:", failures);
    }

    [Fact]
    public void An_instrument_name_always_means_the_same_kind_and_unit()
    {
        var failures = PublishedInstruments()
            .GroupBy(static instrument => instrument.Name, StringComparer.Ordinal)
            .Where(static group => group
                .Select(static instrument => (Kind: instrument.GetType().GetGenericTypeDefinition(), instrument.Unit))
                .Distinct()
                .Count() > 1)
            .Select(static group => group.Key);

        RuleAssert.Empty("Instruments registered more than once must agree on kind and unit:", failures);
    }

    [Fact]
    public void The_documented_inventory_matches_the_published_instruments()
    {
        var published = PublishedInstruments()
            .Select(static instrument => instrument.Name)
            .ToHashSet(StringComparer.Ordinal);
        using var inventory = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(InventoryPath));
        var documented = inventory.RootElement.GetProperty("instruments").EnumerateArray()
            .Where(item => item.GetProperty("scope").GetString() == MeterName)
            .Select(item => item.GetProperty("name").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        RuleAssert.Empty("Instruments missing from the observability instrument inventory:", published.Except(documented).Order());
        RuleAssert.Empty("Inventory entries naming no published instrument:", documented.Except(published).Order());
    }

    [Fact]
    public void Registered_metadata_matches_runtime_instances()
    {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(InventoryPath));
        var declarations = document.RootElement.GetProperty("instruments").EnumerateArray()
            .Where(item => item.GetProperty("scope").GetString() == MeterName)
            .ToDictionary(item => item.GetProperty("name").GetString()!, StringComparer.Ordinal);
        foreach (var instrument in PublishedInstruments())
        {
            var item = declarations[instrument.Name];
            Assert.Equal(item.GetProperty("kind").GetString(), instrument.GetType().Name.Split('`')[0]);
            Assert.Equal(item.GetProperty("unit").GetString(), instrument.Unit);
            Assert.Equal(item.GetProperty("description").GetString(), instrument.Description);
            Type numeric = instrument.GetType().GenericTypeArguments.Single();
            Assert.Equal(item.GetProperty("numericType").GetString(), numeric == typeof(int) ? "int" :
                numeric == typeof(long) ? "long" : numeric == typeof(double) ? "double" : numeric.Name);
            Assert.Equal("5.0.0", instrument.Meter.Version);
        }
    }

    private static List<Instrument> PublishedInstruments()
    {
        // Instruments are created by static initialisers and collector construction.
        foreach (string typeName in new[]
        {
            "Rowles.LeanCorpus.Diagnostics.StoreTelemetry",
            "Rowles.LeanCorpus.Diagnostics.LeanCorpusMaintenanceMetrics",
        })
        {
            var type = ArchitectureContext.CoreAssembly.GetType(typeName, throwOnError: true)!;
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        }

        using var collector = new MeterMetricsCollector();
        var instruments = new List<Instrument>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter.Name == MeterName)
                    instruments.Add(instrument);
            },
        };
        listener.Start();
        Assert.NotEmpty(instruments);
        return instruments;
    }

    [GeneratedRegex(@"^leancorpus(\.[a-z0-9_]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex InstrumentName();
}
