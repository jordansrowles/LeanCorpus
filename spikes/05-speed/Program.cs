using System.Diagnostics;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Parsing;

using var index = LeanCorpusIndexHandle.Open(args[0]);
using var lease = index.AcquireSearcher();
string[] texts = ["common", "w5", "w5 AND w90", "w1 OR w2 OR w3 OR w4", "\"common w5\"", "w77*"];
var parser = new QueryParser("body", new StandardAnalyser(), QueryParserOptions.Default);
// Warm up every query several times before timing any. Warming one just before timing it left the first query
// partly optimised when the host was busy.
for (int pass = 0; pass < 4; pass++)
    foreach (var text in texts)
    {
        var query = parser.Parse(text); var warm = Stopwatch.StartNew();
        while (warm.ElapsedMilliseconds < 300) lease.Searcher.Search(query, 10, CancellationToken.None);
    }
foreach (var text in texts)
{
    var query = parser.Parse(text);
    var times = new List<double>(); var stop = Stopwatch.StartNew(); var found = lease.Searcher.Search(query, 10);
    while (times.Count < 1200 && stop.ElapsedMilliseconds < 500) { var s = Stopwatch.GetTimestamp(); found = lease.Searcher.Search(query, 10, CancellationToken.None); times.Add(Stopwatch.GetElapsedTime(s).TotalMicroseconds); }
    times.Sort();
    Console.WriteLine($"{text,-24} {times[times.Count / 2],8:F1} {times[0],8:F1}  hits {found.TotalHits} first {found.ScoreDocs[0].DocId}");
}
