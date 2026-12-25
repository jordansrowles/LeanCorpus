using System.Globalization;
using System.Numerics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Compares range facets and date histograms with counts worked out from the documents, using exact numbers.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class RangeFacetReferenceTests : IClassFixture<RangeFacetReferenceTests.Shelf>
{
    private const long LargestExact = 1L << 53;

    private readonly Shelf _shelf;

    public RangeFacetReferenceTests(Shelf shelf) => _shelf = shelf;

    #region Ranges

    [Fact(DisplayName = "Range facets: Random ranges count the same documents as working it out from the documents")]
    public void RandomRanges_CountTheSameDocuments()
    {
        var random = new Random(20261224); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 1_500; round++)
        {
            int count = random.Next(1, 7);
            bool apart = random.Next(2) == 0;
            var order = (FacetBucketOrder)random.Next(4);
            int offset = random.Next(3), limit = random.Next(4) == 0 ? random.Next(5) : int.MaxValue;
            bool missing = random.Next(2) == 0;
            switch (random.Next(4))
            {
                case 0:
                    var numbers = Ranges(random, count, apart, Shelf.Numbers, static (label, low, high, includeLow, includeHigh) => new NumericRange(label, low, high, includeLow, includeHigh));
                    Check(new NumericRangeFacetRequest("number", numbers, offset, limit, order, missing), book => book.Numbers.Select(Exact.Of),
                        numbers.Select(range => (range.Label, Test(range.LowerBound is { } low ? Exact.Of(low) : null, range.UpperBound is { } high ? Exact.Of(high) : null, range.IncludeLower, range.IncludeUpper))));
                    break;
                case 1:
                    var mixed = Ranges(random, count, apart, Shelf.WholeBounds, static (label, low, high, includeLow, includeHigh) => new NumericRange(label, low, high, includeLow, includeHigh));
                    Check(new NumericRangeFacetRequest("whole", mixed, offset, limit, order, missing), book => book.Wholes.Select(Exact.Of),
                        mixed.Select(range => (range.Label, Test(range.LowerBound is { } low ? Exact.Of(low) : null, range.UpperBound is { } high ? Exact.Of(high) : null, range.IncludeLower, range.IncludeUpper))));
                    break;
                case 2:
                    var wholes = Ranges(random, count, apart, Shelf.Wholes, static (label, low, high, includeLow, includeHigh) => new Int64Range(label, low, high, includeLow, includeHigh));
                    Check(new Int64RangeFacetRequest("whole", wholes, offset, limit, order, missing), book => book.Wholes.Select(Exact.Of),
                        wholes.Select(range => (range.Label, Test(range.LowerBound is { } low ? Exact.Of(low) : null, range.UpperBound is { } high ? Exact.Of(high) : null, range.IncludeLower, range.IncludeUpper))));
                    break;
                default:
                    var dates = Ranges(random, count, apart, Shelf.DateBounds, static (label, low, high, includeLow, includeHigh) => new DateRange(label, low, high, includeLow, includeHigh));
                    Check(new DateRangeFacetRequest("date", dates, offset, limit, order, missing), book => book.Dates.Select(date => Exact.Of(date.UtcTicks)),
                        dates.Select(range => (range.Label, Test(range.LowerBound is { } low ? Exact.Of(low.UtcTicks) : null, range.UpperBound is { } high ? Exact.Of(high.UtcTicks) : null, range.IncludeLower, range.IncludeUpper))));
                    break;
            }
        }
    }

    /// <summary>Ranges between random bounds. When they are apart, each starts where the one before it ends or later.</summary>
    private static TRange[] Ranges<TValue, TRange>(Random random, int count, bool apart, TValue[] values, Func<string, TValue?, TValue?, bool, bool, TRange> create)
        where TValue : struct, IComparable<TValue>
    {
        var ranges = new List<TRange>();
        TValue[] cuts = [.. Enumerable.Range(0, count + 1).Select(_ => values[random.Next(values.Length)]).Order()];
        bool lastIncluded = false;
        for (int i = 0; i < count; i++)
        {
            TValue? low = apart ? cuts[i] : values[random.Next(values.Length)], high = apart ? cuts[i + 1] : values[random.Next(values.Length)];
            if (random.Next(6) == 0 && (!apart || i == 0))
                low = null;
            if (random.Next(6) == 0 && (!apart || i == count - 1))
                high = null;
            if (low is { } first && high is { } second && first.CompareTo(second) > 0)
                (low, high) = (high, low);
            bool includeLow = apart ? !lastIncluded && random.Next(3) > 0 : random.Next(2) == 0, includeHigh = random.Next(2) == 0;
            if (low is { } from && high is { } to && from.CompareTo(to) == 0)
            {
                if (apart && lastIncluded)
                    continue;
                includeLow = includeHigh = true;
            }

            lastIncluded = includeHigh;
            ranges.Add(create($"range {random.Next(100):00} {i}", low, high, includeLow, includeHigh));
        }

        // A caller may list its ranges in any order.
        TRange[] result = [.. ranges];
        random.Shuffle(result);
        return result.Length > 0 ? result : [create("all", null, null, true, true)];
    }

    private static Func<Exact, bool> Test(Exact? low, Exact? high, bool includeLow, bool includeHigh) => value =>
        value.IsNumber
        && (low is not { } from || value.CompareTo(from) is var below && (below > 0 || below == 0 && includeLow))
        && (high is not { } to || value.CompareTo(to) is var above && (above < 0 || above == 0 && includeHigh));

    private void Check(IFacetRequest request, Func<Book, IEnumerable<Exact>> read, IEnumerable<(string Label, Func<Exact, bool> Contains)> ranges)
    {
        Book[] books = [.. _shelf.Books.Where(book => book.Matches)];
        var buckets = ranges.Select(range => new FacetBucket(range.Label, books.Count(book => read(book).Any(range.Contains)))).ToList();
        CheckBuckets(request, buckets, books.Count(book => !read(book).Any()));
    }

    #endregion

    #region Histograms

    public static TheoryData<string> IntervalNames => new(Intervals.Keys);

    private static readonly Dictionary<string, (DateHistogramInterval Interval, Func<DateTime, DateTime> Start, Func<DateTime, DateTime> Next)> Intervals = new()
    {
        ["day"] = (DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Day), date => date.Date, start => start.AddDays(1)),
        ["week"] = (DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Week), date => date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7)), start => start.AddDays(7)),
        ["month"] = (DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Month), date => new DateTime(date.Year, date.Month, 1), start => start.AddMonths(1)),
        ["quarter"] = (DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Quarter), date => new DateTime(date.Year, date.Month - (date.Month - 1) % 3, 1), start => start.AddMonths(3)),
        ["year"] = (DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Year), date => new DateTime(date.Year, 1, 1), start => start.AddYears(1)),
        ["minute"] = (DateHistogramInterval.Minute, date => Fixed(date, TimeSpan.FromMinutes(1)), start => FixedEnd(start, TimeSpan.FromMinutes(1))),
        ["hour"] = (DateHistogramInterval.Hour, date => Fixed(date, TimeSpan.FromHours(1)), start => FixedEnd(start, TimeSpan.FromHours(1))),
        ["7 ms"] = (DateHistogramInterval.Fixed(TimeSpan.FromMilliseconds(7)), date => Fixed(date, TimeSpan.FromMilliseconds(7)), start => FixedEnd(start, TimeSpan.FromMilliseconds(7))),
        ["1000 days"] = (DateHistogramInterval.Fixed(TimeSpan.FromDays(1000)), date => Fixed(date, TimeSpan.FromDays(1000)), start => FixedEnd(start, TimeSpan.FromDays(1000))),
    };

    /// <summary>The start of a fixed bucket, counted from 1970. The first bucket starts no earlier than the first date there is.</summary>
    private static DateTime Fixed(DateTime date, TimeSpan width) => new(Math.Max(FixedStart(date, width), 0));

    private static DateTime FixedEnd(DateTime start, TimeSpan width) => new(FixedStart(start, width) + width.Ticks);

    private static long FixedStart(DateTime date, TimeSpan width)
    {
        long ticks = date.Ticks - DateTime.UnixEpoch.Ticks;
        return ticks - (ticks % width.Ticks + width.Ticks) % width.Ticks + DateTime.UnixEpoch.Ticks;
    }

    [Theory(DisplayName = "Date histogram: Every interval counts the same documents as working it out from the dates")]
    [MemberData(nameof(IntervalNames))]
    public void Histogram_CountsTheSameDocuments(string name)
    {
        var (interval, startOf, next) = Intervals[name];
        Book[] books = [.. _shelf.Books.Where(book => book.Matches)];
        var expected = books.SelectMany(book => book.Dates.Select(date => startOf(date.UtcDateTime)).Distinct())
            .GroupBy(start => start).Select(group => (Start: group.Key, Count: group.Count())).OrderBy(bucket => bucket.Start).ToArray();
        Assert.True(expected.Length > 3);
        FacetBucket[] buckets = [.. expected.Select(bucket => new FacetBucket(Text(bucket.Start), bucket.Count))];

        foreach (var order in Enum.GetValues<FacetBucketOrder>())
        {
            foreach (var (offset, limit) in new[] { (0, int.MaxValue), (1, 2), (0, 0), (1_000, 5) })
            {
                var facet = CheckBuckets(new DateHistogramFacetRequest("date", interval, offset, limit, order, includeMissing: true), buckets, books.Count(book => book.Dates.Count == 0));
                Assert.Equal(
                    facet.Buckets.Where(bucket => !bucket.IsMissing).Select(bucket => expected.Single(item => Text(item.Start) == bucket.Value)).Select(item => (item.Start, End(item.Start), item.Count)),
                    facet.DateHistogramBuckets!.Select(bucket => (bucket.Start.UtcDateTime, bucket.End.UtcDateTime, bucket.Count)));
            }
        }

        static string Text(DateTime start) => new DateTimeOffset(start, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture);

        // The last bucket ends with the last millisecond there is.
        DateTime End(DateTime start)
        {
            try { return next(start); }
            catch (ArgumentOutOfRangeException) { return DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()).UtcDateTime; }
        }
    }

    #endregion

    #region Helpers

    private FacetResult CheckBuckets(IFacetRequest request, IReadOnlyList<FacetBucket> expected, int missing)
    {
        var query = new TermQuery("body", "common");
        var (results, facets) = _shelf.Searcher.SearchWithFacetRequests(query, 3, [request]);
        var facet = Assert.Single(facets);
        bool counted = request.IncludeMissing && missing > 0;
        IEnumerable<FacetBucket> ordered = request.Order switch
        {
            FacetBucketOrder.CountDescending => expected.OrderByDescending(bucket => bucket.Count).ThenBy(bucket => bucket.Value, StringComparer.Ordinal),
            FacetBucketOrder.CountAscending => expected.OrderBy(bucket => bucket.Count).ThenBy(bucket => bucket.Value, StringComparer.Ordinal),
            FacetBucketOrder.ValueAscending => expected.OrderBy(bucket => bucket.Value, StringComparer.Ordinal),
            _ => expected.OrderByDescending(bucket => bucket.Value, StringComparer.Ordinal),
        };

        Assert.Equal(_shelf.Books.Count(book => book.Matches), results.TotalHits);
        Assert.Equal(expected.Count + (counted ? 1 : 0), facet.TotalBucketCount);
        Assert.Equal(request.IncludeMissing ? missing : null, facet.MissingCount);
        if (counted && request.Order is FacetBucketOrder.CountDescending or FacetBucketOrder.CountAscending)
        {
            // The place of the missing bucket is not part of this check.
            var all = Assert.Single(_shelf.Searcher.SearchWithFacetRequests(query, 3, [Whole(request)]).Facets).Buckets;
            Assert.Equal(ordered, all.Where(bucket => !bucket.IsMissing));
            Assert.Equal(all.Skip(request.Offset).Take(request.Limit), facet.Buckets);
        }
        else
        {
            Assert.Equal((counted ? ordered.Append(FacetBucket.Missing(missing)) : ordered).Skip(request.Offset).Take(request.Limit), facet.Buckets);
        }

        return facet;
    }

    private static IFacetRequest Whole(IFacetRequest request) => request switch
    {
        NumericRangeFacetRequest numeric => new NumericRangeFacetRequest(numeric.Field, numeric.Ranges, order: numeric.Order, includeMissing: true),
        Int64RangeFacetRequest whole => new Int64RangeFacetRequest(whole.Field, whole.Ranges, order: whole.Order, includeMissing: true),
        DateRangeFacetRequest date => new DateRangeFacetRequest(date.Field, date.Ranges, order: date.Order, includeMissing: true),
        DateHistogramFacetRequest histogram => new DateHistogramFacetRequest(histogram.Field, histogram.Interval, order: histogram.Order, includeMissing: true),
        _ => throw new ArgumentOutOfRangeException(nameof(request)),
    };

    /// <summary>A number without rounding: a whole number times a power of two.</summary>
    private readonly record struct Exact(BigInteger Scaled, bool IsNumber = true) : IComparable<Exact>
    {
        private const int Shift = 1_074;

        internal static Exact Of(long value) => new((BigInteger)value << Shift);

        internal static Exact Of(double value)
        {
            long bits = BitConverter.DoubleToInt64Bits(value);
            int exponent = (int)(bits >> 52 & 0x7FF);
            long mantissa = bits & 0xF_FFFF_FFFF_FFFF | (exponent == 0 ? 0 : 1L << 52);
            var scaled = (BigInteger)mantissa << Math.Max(exponent - 1, 0);
            return new(bits < 0 ? -scaled : scaled, !double.IsNaN(value));
        }

        public int CompareTo(Exact other) => Scaled.CompareTo(other.Scaled);
    }

    internal sealed record Book(bool Matches, IReadOnlyList<double> Numbers, IReadOnlyList<long> Wholes, IReadOnlyList<DateTimeOffset> Dates);

    public sealed class Shelf : IDisposable
    {
        internal static readonly double[] Numbers = [double.MinValue, -1e300, -3, -2.5, -double.Epsilon, 0, -0.0, double.Epsilon, 1e-30, 1, 2.5, 3, LargestExact, LargestExact + 2, 1e300, double.MaxValue];
        internal static readonly long[] Wholes = [long.MinValue, long.MinValue + 1, -LargestExact - 1, -3, -1, 0, 1, 3, LargestExact - 1, LargestExact, LargestExact + 1, long.MaxValue - 1, long.MaxValue];
        internal static readonly double[] WholeBounds = [.. Numbers, -9_223_372_036_854_775_808d, 9_223_372_036_854_775_808d, 9_223_372_036_854_774_784d, 0.5, -0.5, LargestExact - 1, -LargestExact, -LargestExact - 2, 1e19, -1e19];
        internal static readonly DateTimeOffset[] Dates =
        [
            DateTimeOffset.MinValue, At(1, 1, 7), At(1969, 12, 31, 23), At(1970, 1, 1), At(1970, 1, 1).AddMilliseconds(-1), At(2024, 2, 29, 12), At(2024, 12, 30), At(2025, 1, 1), At(2025, 1, 5, 23),
            At(2025, 3, 31), At(2025, 4, 1), At(2025, 4, 1).AddMilliseconds(1), At(2025, 4, 1).AddMilliseconds(2), At(2025, 4, 1, 0, 1), At(9998, 6, 1), At(9999, 10, 1), At(9999, 11, 15), At(9999, 12, 31, 23), DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()),
        ];

        /// <summary>The same instants, those just around them, and some that a millisecond is too coarse for.</summary>
        internal static readonly DateTimeOffset[] DateBounds =
        [
            .. Dates, DateTimeOffset.MaxValue, At(2025, 4, 1).AddTicks(1), At(2025, 4, 1).AddTicks(5_000), At(2025, 4, 1).AddTicks(9_999), At(2025, 4, 1).AddTicks(-1), At(1970, 1, 1).AddTicks(-1),
            At(1970, 1, 1).AddTicks(-9_999), new DateTimeOffset(2025, 4, 1, 5, 30, 0, TimeSpan.FromHours(5.5)),
        ];

        private readonly TestDirectoryFixture _fixture = new();
        private readonly MMapDirectory _directory;

        public Shelf()
        {
            var random = new Random(7); // NOSONAR: S2245, repeatable test data, not security.
            _directory = new MMapDirectory(_fixture.Path);
            using (var writer = new IndexWriter(_directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance }))
            {
                for (int i = 0; i < 120; i++)
                {
                    var book = new Book(random.Next(5) > 0, Pick(random, [.. Numbers, double.NaN, double.PositiveInfinity, double.NegativeInfinity]), Pick(random, Wholes), Pick(random, Dates));
                    Books.Add(book);
                    var document = new LeanDocument();
                    document.Add(new TextField("body", book.Matches ? "common" : "rare"));
                    foreach (double number in book.Numbers)
                        document.Add(new NumericField("number", number));
                    foreach (long whole in book.Wholes)
                        document.Add(new Int64Field("whole", whole));
                    foreach (var date in book.Dates)
                        document.Add(new Int64Field("date", date.ToUnixTimeMilliseconds()));
                    writer.AddDocument(document);
                    if (i % 40 == 39)
                        writer.Commit();
                }
            }

            Searcher = new IndexSearcher(_directory);
        }

        internal List<Book> Books { get; } = [];
        internal IndexSearcher Searcher { get; }

        private static T[] Pick<T>(Random random, T[] values) => [.. Enumerable.Range(0, Math.Max(random.Next(-1, 4), 0)).Select(_ => values[random.Next(values.Length)])];

        private static DateTimeOffset At(int year, int month, int day, int hour = 0, int minute = 0) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

        public void Dispose()
        {
            Searcher.Dispose();
            _directory.Dispose();
            _fixture.Dispose();
        }
    }

    #endregion
}
