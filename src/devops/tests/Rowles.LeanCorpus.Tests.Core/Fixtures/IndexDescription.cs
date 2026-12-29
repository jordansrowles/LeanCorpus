namespace Rowles.LeanCorpus.Tests.Core.Fixtures;

/// <summary>
/// Everything that a segment can return, for every field and document, as lines of text. Two segments with the same
/// lines hold the same content, however their files are written.
/// </summary>
internal static class IndexDescription
{
    /// <summary>What an index with one segment returns.</summary>
    public static string[] OfOneSegment(MMapDirectory directory)
    {
        using var searcher = new IndexSearcher(directory);
        return Of(Assert.Single(searcher.GetSegmentReaders()));
    }

    /// <summary>What every segment of an index returns, in order.</summary>
    public static string[] OfEverySegment(MMapDirectory directory)
    {
        using var searcher = new IndexSearcher(directory);
        return [.. searcher.GetSegmentReaders().SelectMany(Of)];
    }

    private static string[] Of(SegmentReader reader)
    {
        var facts = new List<string>();
        string[] fields = [.. reader.Info.FieldNames.Order(StringComparer.Ordinal)];
        Fact("documents", reader.MaxDoc, reader.Info.LiveDocCount, string.Join(',', fields));
        foreach (string field in fields)
        {
            Fact(field, "columns", reader.HasNumericDocValues(field), reader.HasInt64DocValues(field), reader.HasSortedDocValues(field),
                reader.HasSortedSetDocValues(field), reader.HasSortedNumericDocValues(field), reader.HasSortedInt64DocValues(field),
                reader.HasBinaryDocValues(field), reader.HasNumericIndex(field), reader.HasInt64Index(field),
                reader.HasNumericCompanionPoints(field), reader.HasInt64CompanionPoints(field), reader.HasNaNAmongRepeatedNumbers(field),
                reader.HasSingleValuesOutsideSet(field));
            Fact(field, "terms", Join(reader.GetSortedDocValueTerms(field)), Join(reader.GetSortedSetDocValueTerms(field)));
            Points("range", reader.GetNumericRange(field, double.NegativeInfinity, double.PositiveInfinity));
            Points("part", reader.GetNumericRange(field, -3, 7.5));
            Points("set", reader.GetNumericPointsInSet(field, new HashSet<double> { -1, 0.25, 4 }));
            Points("whole range", reader.GetInt64Range(field, long.MinValue, long.MaxValue));
            Points("whole part", reader.GetInt64Range(field, -1, 2));
            Points("whole set", reader.GetInt64PointsInSet(field, new HashSet<long> { -1, 0, 4 }));

            void Points<T>(string kind, List<(int DocId, T Value)> points) => Fact(field, kind, Join(points.Order()));
        }

        foreach (var (term, _) in reader.GetTermsWithPrefix(""))
        {
            Fact(term, reader.GetDocFreqByQualified(term), reader.GetCollectionFrequency(term));
            using var postings = reader.GetPostingsEnumWithPositions(term);
            while (postings.MoveNext())
            {
                // The length weight of a document without the field is never used, and is not compared.
                Fact(term, postings.DocId, postings.Freq, reader.GetNorm(postings.DocId, term[..term.IndexOf('\0')]),
                    Join(postings.GetCurrentPositions().ToArray()));
            }
        }

        ParentBitSet? parents = reader.GetParentBitSet();
        for (int doc = 0; doc < reader.MaxDoc; doc++)
        {
            Fact(doc, "live", reader.IsLive(doc), parents?.IsParent(doc));
            foreach (var (field, values) in reader.GetStoredFields(doc).OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                Fact(doc, field, "stored", Join(values));
            foreach (var (field, values) in reader.GetStoredBinaryFields(doc).OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                Fact(doc, field, "stored bytes", Join(values.Select(Convert.ToHexString)));
            foreach (var (field, entries) in (reader.GetTermVectors(doc) ?? []).OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                foreach (var entry in entries.OrderBy(static entry => entry.Term, StringComparer.Ordinal))
                    Fact(doc, field, "vector", entry.Term, entry.Freq, Join(entry.Positions), Join(entry.StartOffsets), Join(entry.EndOffsets));
            }

            foreach (string field in fields)
            {
                Fact(doc, field, "length", reader.GetFieldBoost(doc, field), reader.GetFieldLength(doc, field),
                    reader.HasFieldValue(field, doc));
                // The search tree answers for a single value when there is one, so the columns are read by themselves too.
                if (reader.TryGetNumericDocValues(field, out var column) && column.TryGetValue(doc, out double inColumn))
                    Fact(doc, field, "number in the column", inColumn);
                if (reader.TryGetInt64RangeColumn(field, out var wholeColumn) && wholeColumn.TryGetValue(doc, out long wholeInColumn))
                    Fact(doc, field, "whole number in the column", wholeInColumn);
                if (reader.TryGetNumericValue(field, doc, out double number))
                    Fact(doc, field, "number", number);
                if (reader.TryGetInt64Value(field, doc, out long whole))
                    Fact(doc, field, "whole number", whole);
                if (reader.TryGetSortedDocValue(field, doc, out string text))
                    Fact(doc, field, "text", text);
                if (reader.TryGetSortedSetDocValues(field, doc, out var texts))
                    Fact(doc, field, "texts", Join(texts));
                if (reader.TryGetSortedNumericDocValues(field, doc, out var numbers))
                    Fact(doc, field, "numbers", Join(numbers));
                if (reader.TryGetSortedInt64DocValues(field, doc, out var wholes))
                    Fact(doc, field, "whole numbers", Join(wholes));
                if (reader.TryGetBinaryDocValues(field, doc, out var bytes))
                    Fact(doc, field, "bytes", Join(bytes.Select(Convert.ToHexString)));
                if (reader.GetVector(field, doc) is { } vector)
                    Fact(doc, field, "vector", Join(vector));
            }
        }

        return [.. facts];

        void Fact(params object?[] parts) => facts.Add(Join(parts));
    }

    private static string Join<T>(IEnumerable<T>? values)
        => values is null ? "-" : string.Join('|', values.Select(static value => FormattableString.Invariant($"{value}")));
}
