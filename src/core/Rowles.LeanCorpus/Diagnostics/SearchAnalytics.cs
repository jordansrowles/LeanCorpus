using System.Text.Json;
using Rowles.LeanCorpus.Serialisation;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// Thread-safe ring buffer of per-search events. Events are captured in
/// <see cref="Search.Searcher.IndexSearcher.Search(Search.Query, int)"/> when wired via
/// <see cref="Search.Searcher.IndexSearcherConfig.SearchAnalytics"/>.
/// </summary>
public sealed class SearchAnalytics
{
    private readonly LinkedList<SearchEvent> _events = new();
    private readonly int _capacity;
    private readonly Lock _lock = new();

    /// <summary>Creates a new analytics buffer with the given capacity (drop-oldest on overflow).</summary>
    public SearchAnalytics(int capacity = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    /// <summary>
    /// Whether each event holds the text of the query, such as <c>+body:run -title:"red apple"~2</c>, cut at 4,096
    /// characters. Searches can hold personal data, so only the type of the query is recorded unless you turn this
    /// on. Default: <see langword="false"/>.
    /// </summary>
    public bool IncludeQueryText { get; init; }

    /// <summary>Records a search event. Called internally by IndexSearcher.</summary>
    internal void Record(Search.Query query, TimeSpan elapsed, int totalHits, bool cacheHit)
    {
        var evt = new SearchEvent
        {
            Timestamp = DateTime.UtcNow,
            QueryType = query.GetType().Name,
            Query = QueryText.For(query, IncludeQueryText),
            ElapsedMs = Math.Round(elapsed.TotalMilliseconds, 2),
            TotalHits = totalHits,
            CacheHit = cacheHit
        };

        lock (_lock)
        {
            if (_events.Count == _capacity)
                _events.RemoveFirst();
            _events.AddLast(evt);
        }
    }

    /// <summary>
    /// Removes up to <paramref name="count"/> of the most recent events from the buffer and returns them, oldest first.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    public List<SearchEvent> GetRecentEvents(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (_lock)
        {
            var events = new List<SearchEvent>(Math.Min(count, _events.Count));
            for (; count > 0 && _events.Last is { } last; count--)
            {
                events.Add(last.Value);
                _events.RemoveLast();
            }
            events.Reverse();
            return events;
        }
    }

    /// <summary>Returns all buffered events as an enumerable, draining the buffer.</summary>
    public IEnumerable<SearchEvent> DrainEvents()
    {
        while (TakeOldest() is { } evt)
            yield return evt;
    }

    private SearchEvent? TakeOldest()
    {
        lock (_lock)
        {
            var first = _events.First;
            if (first is not null)
                _events.RemoveFirst();
            return first?.Value;
        }
    }

    /// <summary>Exports all buffered events as JSON to the given writer, draining the buffer.</summary>
    public void ExportJson(TextWriter writer)
    {
        writer.Write('[');
        bool first = true;
        foreach (var evt in DrainEvents())
        {
            if (!first) writer.Write(',');
            writer.Write(JsonSerializer.Serialize(evt, LeanCorpusJsonContext.Default.SearchEvent));
            first = false;
        }
        writer.Write(']');
    }
}
