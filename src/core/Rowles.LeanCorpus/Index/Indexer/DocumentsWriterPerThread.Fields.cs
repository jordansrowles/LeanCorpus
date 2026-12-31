using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Index.Indexer.Columns;

namespace Rowles.LeanCorpus.Index.Indexer;

internal sealed partial class DocumentsWriterPerThread
{
    internal void ValidateTokenBudget(LeanDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int budget = _config.MaxTokensPerDocument;
        if (budget <= 0 || _config.TokenBudgetPolicy != TokenBudgetPolicy.Reject)
            return;

        // The limit is for a field of the document, whether its words come in one value or in many.
        _budgetTokenCounts.Clear();
        foreach (var field in doc.Fields)
        {
            if (field is not TextField textField)
                continue;

            ReadOnlySpan<char> input = textField.Value.AsSpan();
            CharFilterResult? filtered = null;
            if (_config.CharFilters.Count > 0)
            {
                filtered = ApplyCharFilters(textField.Value);
                input = filtered.Text.AsSpan();
            }

            var analyser = _fieldAnalysers.GetValueOrDefault(textField.Name, _analyser);
            _countingTokenSink.Reset(_budgetTokenCounts.GetValueOrDefault(textField.Name));
            analyser.Analyse(input, _countingTokenSink);
            if (_countingTokenSink.Count > budget)
                throw new TokenBudgetExceededException(_countingTokenSink.Count, budget);
            _budgetTokenCounts[textField.Name] = _countingTokenSink.Count;
        }
    }

    private int NumberStoredField(string name)
    {
        StoredFieldNumbering?.Add(name);
        if (StoredFieldIdToName.Count == 0 && StoredFieldNumbering is { } shared)
        {
            foreach (string known in shared.Names)
            {
                _storedFieldNameToId.Add(known, StoredFieldIdToName.Count);
                StoredFieldIdToName.Add(known);
            }
        }

        if (!_storedFieldNameToId.TryGetValue(name, out int id))
        {
            id = StoredFieldIdToName.Count;
            _storedFieldNameToId.Add(name, id);
            StoredFieldIdToName.Add(name);
        }

        return id;
    }

    private void AppendStored(string name, StoredFieldValue value, bool storeDocValues)
    {
        if (!_storedFieldNameToId.TryGetValue(name, out int id))
            id = NumberStoredField(name);
        AddCounted(StoredFieldIds, id);
        AddCounted(StoredValues, value);
        _estimatedRamBytes += value.IsBinary
            ? RetainedSize.OfArray(value.BinaryValue?.Length ?? 0, sizeof(byte))
            : RetainedSize.OfString(value.StringValue);
        if (storeDocValues)
        {
            // Both columns hold the same copy, which was counted above.
            if (value.IsBinary)
                AddMultiValue(BinaryDocValues, name, DocCount, value.BinaryValue ?? []);

        }
    }

    private void IndexTextField(string fieldName, string value, int docId, FieldIndexOptions indexOptions)
    {
        var analyser = _fieldAnalysers.GetValueOrDefault(fieldName, _analyser);
        int budget = _config.MaxTokensPerDocument;
        // Earlier values of the field have used part of the limit.
        if (budget > 0 && DocTokenCounts.TryGetValue(fieldName, out var counts) && docId < counts.Length)
        {
            budget -= counts[docId];
            if (budget <= 0 && _config.TokenBudgetPolicy == TokenBudgetPolicy.Truncate)
                return;
        }

        int previousPosition = _lastTextPositions.TryGetValue(fieldName, out var last) && last.DocId == docId
            ? AddPositionGap(last.Position)
            : -1;
        _spanPostingSink.Reset(fieldName, docId, previousPosition, indexOptions, budget, _config.TokenBudgetPolicy);
        try
        {
            if (_config.CharFilters.Count > 0)
                ApplyCharFilters(value).Analyse(analyser, _spanPostingSink);
            else
                analyser.Analyse(value.AsSpan(), _spanPostingSink);
        }
        catch when (!_spanPostingSink.PostingsFailed)
        {
            _analysisFailed = true;
            throw;
        }

        // An analyser that hides the failure cannot make the postings whole again.
        if (_spanPostingSink.PostingsFailed)
            throw new InvalidOperationException($"The postings of field '{fieldName}' could not be written.");
        // A value without tokens leaves the position of the value before it.
        if (_spanPostingSink.AcceptedCount > 0)
            _lastTextPositions[fieldName] = (docId, _spanPostingSink.LastPosition);
        AddTokenCount(fieldName, docId, _spanPostingSink.AcceptedCount);
        FieldNames.Add(fieldName);
    }

    private int AddPositionGap(int position)
        => (int)Math.Min((long)position + _config.RepeatedValuePositionGap, SpanPostingTokenSink.MaxPosition);

    private CharFilterResult ApplyCharFilters(string source)
    {
        var filtered = new CharFilterResult(source);
        foreach (var charFilter in _config.CharFilters)
            filtered = filtered.Apply(charFilter);
        return filtered;
    }

    private void AddTokenCount(string fieldName, int docId, int tokenCount)
    {
        if (!DocTokenCounts.TryGetValue(fieldName, out var counts))
        {
            counts = new int[16];
            DocTokenCounts[fieldName] = counts;
            _estimatedRamBytes += counts.Length * sizeof(int);
        }
        if (docId >= counts.Length)
        {
            int previousLength = counts.Length;
            Array.Resize(ref counts, Math.Max(counts.Length * 2, docId + 1));
            _estimatedRamBytes += (counts.Length - previousLength) * sizeof(int);
        }
        counts[docId] += tokenCount;
        DocTokenCounts[fieldName] = counts; // Update reference in case of resize
    }

    /// <summary>
    /// The usage the field is written with. A buffer keeps the usage it first wrote a field with, so its
    /// segment record stays true; the per-thread cache is dropped when imported content widens a usage.
    /// </summary>
    /// <remarks>Called only for the field types whose structures follow the usage.</remarks>
    private FieldUsage UsageOf(string fieldName)
    {
        if (_bufferUsages.TryGetValue(fieldName, out FieldUsage usage))
            return usage;
        int version = _fieldUsages.Version;
        if (version != _usageCacheVersion)
        {
            _usageCache.Clear();
            _usageCacheVersion = version;
        }

        if (!_usageCache.TryGetValue(fieldName, out usage))
        {
            usage = _fieldUsages.Resolve(fieldName);
            _usageCache[fieldName] = usage;
        }

        _bufferUsages[fieldName] = usage;
        return usage;
    }

    /// <summary>
    /// Every field this buffer holds, with the usage it was written with. Fields whose type builds no
    /// usage structures (text, stored-only, spatial and vector fields) are recorded as
    /// <see cref="FieldUsage.None"/>.
    /// </summary>
    internal Dictionary<string, FieldUsage> SegmentFieldUsages()
    {
        var usages = new Dictionary<string, FieldUsage>(_bufferUsages, StringComparer.Ordinal);
        foreach (string field in FieldNames)
            usages.TryAdd(field, FieldUsage.None);

        // The names are shared by the writer's segments, so only those with a value here count.
        var stored = new bool[StoredFieldIdToName.Count];
        foreach (int id in StoredFieldIds)
        {
            if (stored[id])
                continue;
            stored[id] = true;
            usages.TryAdd(StoredFieldIdToName[id], FieldUsage.None);
        }

        return usages;
    }

    private void IndexStringField(string fieldName, string value, int docId, FieldUsage usage)
    {
        FieldNames.Add(fieldName);
        Postings.AddDocOnly(fieldName, value.AsSpan(), docId);


        if ((usage & FieldUsage.Sort) != 0)
        {
            // Populate sorted DV column so collapse/facet behave the same as on the main writer.
            if (!SortedDocValues.TryGetValue(fieldName, out var dvList))
            {
                dvList = new List<string?>();
                SortedDocValues[fieldName] = dvList;
            }
            // The sorted column holds one value per document. A sort by the lowest or highest needs them all, so a
            // document with several also keeps them in the sorted-set column, which faceting fills for every document.
            if ((usage & FieldUsage.Facet) == 0 && docId < dvList.Count && dvList[docId] is { } earlier)
            {
                if (!SortedSetDocValues.TryGetValue(fieldName, out var sets) || !sets.ContainsKey(docId))
                    AddMultiValue(SortedSetDocValues, fieldName, docId, earlier);
                AddMultiValue(SortedSetDocValues, fieldName, docId, value);
            }

            SetPadded(dvList, docId, value);
        }
        if ((usage & FieldUsage.Facet) != 0)
            AddMultiValue(SortedSetDocValues, fieldName, docId, value);
        // A stored value is the same string and is counted there as well: too much is safer than too little.
        if (usage != FieldUsage.None)
            _estimatedRamBytes += RetainedSize.OfString(value);
    }

    /// <summary>
    /// Sets the value of a document in a column that has a place for every document. The places are counted
    /// too: with many fields that few documents have, they take far more memory than the values.
    /// </summary>
    private void SetPadded<T>(List<T> column, int docId, T value)
    {
        int before = column.Capacity;
        int count = column.Count;
        if (count <= docId)
        {
            CollectionsMarshal.SetCount(column, docId + 1);
            CollectionsMarshal.AsSpan(column)[count..].Clear();
        }
        column[docId] = value;
        _estimatedRamBytes += (long)(column.Capacity - before) * Unsafe.SizeOf<T>();
    }

    /// <summary>Adds to a list and counts the places it gets, not only the one that is used.</summary>
    private void AddCounted<T>(List<T> list, T item)
    {
        int before = list.Capacity;
        list.Add(item);
        _estimatedRamBytes += (long)(list.Capacity - before) * Unsafe.SizeOf<T>();
    }

    /// <summary>Adds to a number column and counts the places it gets.</summary>
    private void AddCounted<T>(NumericColumn<T> column, int docId, T value, bool storeDocValues)
        where T : unmanaged, System.Numerics.INumber<T>
    {
        long before = column.AllocatedBytes;
        column.Add(docId, value, storeDocValues);
        _estimatedRamBytes += column.AllocatedBytes - before;
    }

    /// <summary>Sets the value of a document and counts the places the dictionary gets.</summary>
    private void SetCounted<T>(Dictionary<int, T> values, int docId, T value)
    {
        int before = values.Capacity;
        values[docId] = value;
        _estimatedRamBytes += (long)(values.Capacity - before) * (Unsafe.SizeOf<DictionaryEntry<T>>() + sizeof(int));
    }

    /// <summary>The layout of an entry in <see cref="Dictionary{TKey, TValue}"/>, which also has one bucket for each.</summary>
    private readonly record struct DictionaryEntry<T>(uint HashCode, int Next, int Key, T Value);

    /// <summary>Adds a value to a column in which a document can have several.</summary>
    private void AddMultiValue<T>(Dictionary<string, Dictionary<int, List<T>>> columns, string fieldName, int docId, T value)
    {
        if (!columns.TryGetValue(fieldName, out var column))
            columns[fieldName] = column = [];

        if (!column.TryGetValue(docId, out var values))
        {
            // Most documents have one value, and an ordinary list starts with room for four.
            values = new List<T>(1);
            SetCounted(column, docId, values);
            _estimatedRamBytes += ListObjectBytes + RetainedSize.OfArray(1, Unsafe.SizeOf<T>());
        }

        AddCounted(values, value);
    }

    private void IndexNumericField(string fieldName, double value, int docId, bool storeDocValues, bool keepEarlierValues = true)
    {
        FieldNames.Add(fieldName);
        if (!NumericColumns.TryGetValue(fieldName, out var column))
            NumericColumns[fieldName] = column = new NumericColumn<double>(storeDocValues);
        if (keepEarlierValues && column.TryGetLatest(docId, out double earlier))
            AddExtraPoint(NumericExtraPoints, fieldName, docId, earlier);
        AddCounted(column, docId, value, storeDocValues);
    }

    private void AddExtraPoint<T>(Dictionary<string, List<(int DocId, T Value)>> extras, string fieldName, int docId, T value)
    {
        if (!extras.TryGetValue(fieldName, out var points))
            extras[fieldName] = points = [];
        AddCounted(points, (docId, value));
    }

    private void IndexInt64Field(string fieldName, long value, int docId, bool storeDocValues)
    {
        FieldNames.Add(fieldName);
        if (!Int64Columns.TryGetValue(fieldName, out var column))
            Int64Columns[fieldName] = column = new NumericColumn<long>(storeDocValues);
        if (column.TryGetLatest(docId, out long earlier))
            AddExtraPoint(Int64ExtraPoints, fieldName, docId, earlier);
        AddCounted(column, docId, value, storeDocValues);
    }

    private void AddBinaryDocValue(string fieldName, int docId, string value)
    {
        AddBinaryDocValueCore(fieldName, docId, System.Text.Encoding.UTF8.GetBytes(value));
    }

    private void AddBinaryDocValue(string fieldName, int docId, ReadOnlySpan<byte> value)
    {
        AddBinaryDocValueCore(fieldName, docId, value.ToArray());
    }

    private void AddBinaryDocValueCore(string fieldName, int docId, byte[] value)
    {
        AddMultiValue(BinaryDocValues, fieldName, docId, value);
        _estimatedRamBytes += RetainedSize.OfArray(value.Length, sizeof(byte));
    }

    private void TrackFieldBoost(string fieldName, int docId, float boost)
    {
        if (boost == 1.0f) // NOSONAR: S1244, exactly 1 means no boost.
            return;

        if (!FieldBoosts.TryGetValue(fieldName, out var fieldMap))
        {
            fieldMap = new Dictionary<int, float>();
            FieldBoosts[fieldName] = fieldMap;
        }

        // Validation has refused documents with two boosts for one field.
        SetCounted(fieldMap, docId, boost);
    }

    private void IndexVectorField(string fieldName, ReadOnlyMemory<float> value, int docId)
    {
        FieldNames.Add(fieldName);
        if (!Vectors.TryGetValue(fieldName, out var perField))
        {
            perField = new Dictionary<int, ReadOnlyMemory<float>>();
            Vectors[fieldName] = perField;
        }
        // The writer owns accepted vector storage. Callers may reuse or mutate their
        // array after AddDocument returns without affecting buffered or persisted data.
        SetCounted(perField, docId, value.ToArray());
        _estimatedRamBytes += RetainedSize.OfArray(value.Length, sizeof(float));
    }

    private sealed class SpanPostingTokenSink : ISpanTokenSink
    {
        // The end of a word is one past its position.
        internal const int MaxPosition = int.MaxValue - 1;

        private readonly DocumentsWriterPerThread _owner;
        private string _fieldName = string.Empty;
        private int _docId;
        private int _position;
        private FieldIndexOptions _fieldIndexOptions;
        private int _budget;
        private TokenBudgetPolicy _budgetPolicy;

        public SpanPostingTokenSink(DocumentsWriterPerThread owner)
        {
            _owner = owner;
        }

        public int AcceptedCount { get; private set; }
        public int LastPosition => _position;

        /// <summary>Whether writing a posting was started and not finished, which leaves the buffer damaged.</summary>
        public bool PostingsFailed { get; private set; }

        public void Reset(string fieldName, int docId, int previousPosition, FieldIndexOptions indexOptions, int budget,
            TokenBudgetPolicy budgetPolicy)
        {
            _fieldName = fieldName;
            _docId = docId;
            _position = previousPosition;
            _fieldIndexOptions = indexOptions;
            _budget = budget;
            _budgetPolicy = budgetPolicy;
            AcceptedCount = 0;
            PostingsFailed = false;
        }

        public void Add(
            ReadOnlySpan<char> text,
            int startOffset,
            int endOffset,
            string type = Token.DefaultType,
            int positionIncrement = 1,
            byte[]? payload = null)
            => Add(text, startOffset, endOffset, type, positionIncrement, 1, payload);

        public void Add(
            ReadOnlySpan<char> text,
            int startOffset,
            int endOffset,
            string type,
            int positionIncrement,
            int positionLength,
            byte[]? payload)
        {
            if (positionLength != 1)
                throw new InvalidOperationException("Index-time token graphs require FlattenGraphFilter before indexing.");
            // Checked here because a refusal by the postings comes after they have changed.
            if (_fieldIndexOptions >= FieldIndexOptions.DocsAndFreqsAndPositions && (startOffset < 0 || endOffset < startOffset))
                throw new InvalidOperationException($"The analyser of field '{_fieldName}' returned a token from {startOffset} to {endOffset}.");
            if (_budget > 0 && _budgetPolicy == TokenBudgetPolicy.Truncate && AcceptedCount >= _budget)
                return;

            int increment = positionIncrement > 0 ? positionIncrement : 0;
            if (_position < 0 && increment == 0)
                increment = 1;
            // Several values can add up to more than fits. Words that far out share the last position instead of
            // failing after part of the document was added, which would cost every uncommitted document.
            _position = (int)Math.Min((long)_position + increment, MaxPosition);

            PostingsFailed = true;
            _owner.Postings.Add(_fieldName, text, _docId, _position, _fieldIndexOptions,
                payload, startOffset, endOffset);
            PostingsFailed = false;
            AcceptedCount++;
        }
    }

    private sealed class CountingTokenSink : ISpanTokenSink
    {
        public int Count { get; private set; }

        public void Reset(int count) => Count = count;

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset,
            string type = Token.DefaultType, int positionIncrement = 1, byte[]? payload = null)
            => Count++;

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type,
            int positionIncrement, int positionLength, byte[]? payload) => Add(text, startOffset, endOffset, type, positionIncrement, payload);
    }
}
