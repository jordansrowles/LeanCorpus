using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Linq;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Tests.SourceGen.Models;
using Xunit;

namespace Rowles.LeanCorpus.Tests.SourceGen;

/// <summary>Writes documents to an index through generated maps, and reads them back.</summary>
public sealed class GeneratedMapIndexTests
{
    private static readonly DateTimeOffset s_noon = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static void WithIndex(IEnumerable<Parcel> parcels, Action<LeanQueryable<Parcel>> check)
    {
        string path = RepositoryTemporaryStorage.NewPath("tests", "lean-map-");
        System.IO.Directory.CreateDirectory(path);
        try
        {
            using var directory = new MMapDirectory(path);
            using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = ParcelIndex.CreateSchema() }))
            {
                foreach (var parcel in parcels)
                    writer.AddDocument(ParcelIndex.ToDocument(parcel));
                writer.Commit();
            }

            using var searcher = new IndexSearcher(directory);
            check(ParcelIndex.AsQueryable(searcher));
        }
        finally
        {
            System.IO.Directory.Delete(path, recursive: true);
        }
    }

    private static Parcel RoundTrip(Parcel parcel)
    {
        Parcel? result = null;
        WithIndex([parcel], parcels => result = parcels.Single());
        return result!;
    }

    [Fact]
    public void A_whole_document_comes_back()
    {
        var parcel = new Parcel
        {
            Id = "a", Tags = ["red", "blue"], Aliases = ["b"], Sent = s_noon, Seen = s_noon, Day = new(2026, 3, 1),
            Weight = 1.5, Count = 7, Place = new(51.5, -2.25), Label = [0, 255],
        };

        var result = RoundTrip(parcel);

        Assert.Equal(parcel.Tags, result.Tags);
        Assert.Equal(parcel.Aliases, result.Aliases);
        Assert.Equal(parcel.Label, result.Label);
        Assert.Equal(
            (parcel.Id, parcel.Sent, parcel.Seen, parcel.Day, parcel.Weight, parcel.Count, parcel.Place),
            (result.Id, result.Sent, result.Seen, result.Day, result.Weight, result.Count, result.Place));
    }

    [Fact]
    public void An_empty_collection_can_be_indexed_and_read()
    {
        var result = RoundTrip(new Parcel { Id = "a", Aliases = [] });
        Assert.Empty(result.Tags);
        Assert.Null(result.Aliases);
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    [InlineData("sv-SE")]
    public void A_point_is_stored_the_same_way_in_every_culture(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal("51.5,-2.25", new GeoPointField("place", 51.5, -2.25).Value);
            Assert.Equal(new LeanGeoLocation(51.5, -2.25), RoundTrip(new Parcel { Place = new(51.5, -2.25) }).Place);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("51,5,2,25", 51.5, 2.25)]
    [InlineData("-51,5,-2,25", -51.5, -2.25)]
    public void A_point_that_an_earlier_version_stored_with_decimal_commas_can_be_read(string stored, double latitude, double longitude)
    {
        var snapshot = StoredDocument.Create(
            new Dictionary<string, IReadOnlyList<string>> { ["id"] = ["p"], ["loc"] = [stored] }, null);
        Assert.Equal(new LeanGeoLocation(latitude, longitude), GeoProductIndex.FromStoredDocument(snapshot).Location);
    }

    [Fact]
    public void The_last_moment_can_be_stored_as_ticks()
    {
        Assert.Equal(DateTimeOffset.MaxValue, RoundTrip(new Parcel { Seen = DateTimeOffset.MaxValue }).Seen);
        Assert.Equal(DateTimeOffset.MinValue, RoundTrip(new Parcel { Seen = DateTimeOffset.MinValue }).Seen);
    }

    [Fact]
    public void A_whole_number_that_does_not_fit_is_refused()
    {
        Assert.Equal((ulong)long.MaxValue, RoundTrip(new Parcel { Count = long.MaxValue }).Count);
        Assert.Throws<OverflowException>(() => ParcelIndex.ToDocument(new Parcel { Count = ulong.MaxValue }));
    }

    [Fact]
    public void Dates_can_be_searched_and_sorted()
    {
        var parcels = Enumerable.Range(0, 6)
            .Select(i => new Parcel { Id = $"{i}", Sent = s_noon.AddSeconds(i), Seen = i % 2 == 0 ? null : s_noon.AddDays(i), Day = new DateOnly(2026, 3, 1).AddDays(i) })
            .ToList();
        WithIndex(parcels, index =>
        {
            var instant = s_noon.AddSeconds(3);
            var day = new DateOnly(2026, 3, 3);
            Assert.Equal(["4", "5"], index.Where(p => p.Sent > instant).OrderBy(p => p.Id).Select(p => p.Id).ToList());
            Assert.Equal(["3"], index.Where(p => p.Sent == instant).Select(p => p.Id).ToList());
            var seen = s_noon.AddDays(3);
            Assert.Equal(["3", "5"], index.Where(p => p.Seen >= seen).OrderBy(p => p.Id).Select(p => p.Id).ToList());
            Assert.Equal(["0", "1"], index.Where(p => p.Day < day).OrderBy(p => p.Id).Select(p => p.Id).ToList());
            Assert.Throws<NotSupportedException>(() => index.OrderBy(p => p.Place).ToList());
            Assert.Equal(["5", "4", "3"], index.OrderByDescending(p => p.Sent).Take(3).Select(p => p.Id).ToList());
        });
    }

    [Fact]
    public void The_schema_checks_the_vector_dimension()
    {
        var document = new LeanDocument();
        document.Add(new VectorField("v", new float[] { 1, 2 }));
        Assert.Throws<SchemaValidationException>(() => SketchIndex.CreateSchema().Validate(document));
        SketchIndex.CreateSchema().Validate(SketchIndex.ToDocument(new Sketch()));
    }
}
