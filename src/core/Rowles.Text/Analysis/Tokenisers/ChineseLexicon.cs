using Rowles.LeanCorpus.Annotations;
using System.Diagnostics;

namespace Rowles.LeanCorpus.Analysis.Tokenisers;

/// <summary>
/// Provides the default Chinese lexicon for the <see cref="ChineseLexiconTokeniser"/>.
/// Searches parent directories for <c>lexicons/chinese-dict.txt</c>.
/// If the file is not present, the factory falls back to a minimal built-in list.
/// </summary>
/// <remarks>
/// Without a registered lexicon, <c>AnalyserFactory.Create("zh")</c> still uses this list. Register
/// the <c>Rowles.LeanCorpus.Chinese</c> pack, or another jieba-format dictionary, with
/// <c>AnalyserFactory.UseLexicon</c> instead.
/// </remarks>
public static class ChineseLexicon
{
    private static readonly Lazy<(IReadOnlyList<string> Words, bool IsFallback)> _default = new(LoadDefault);

    /// <summary>
    /// Gets the default Chinese word list, loaded from the optional lexicon file.
    /// Falls back to a minimal built-in word list if the file is absent.
    /// </summary>
    /// <remarks>
    /// The fallback is reported through <see cref="IsFallback"/> and a <see cref="Trace"/> warning.
    /// It will be removed in the next major version.
    /// </remarks>
#if ROWLES_TEXT
    [RemoveIn("3.0.0")]
#else
    [RemoveIn("5.0.0")]
#endif
    [Obsolete("Register a Chinese lexicon with AnalyserFactory.UseLexicon, for example the Rowles.LeanCorpus.Chinese pack, or load one with ChineseWordGraphTokeniser.FromFile. The built-in fallback will be removed in the next major version.")]
    public static IReadOnlyList<string> Default => _default.Value.Words;

    /// <summary>
    /// Gets a value indicating whether the default word list is the minimal built-in fallback,
    /// because no <c>lexicons/chinese-dict.txt</c> file was found. Reading it loads the list.
    /// </summary>
    /// <remarks>
    /// The fallback segments most text into single characters, under the same analysis identity as
    /// the full list. Register a lexicon to get real segmentation and an identity that names it.
    /// </remarks>
    public static bool IsFallback => _default.Value.IsFallback;

    private static (IReadOnlyList<string> Words, bool IsFallback) LoadDefault()
    {
        string? path = FindDefaultPath();
        if (path is not null)
        {
            var words = new List<string>();
            using var stream = LexiconFiles.OpenRead(path);
            using var reader = LexiconFiles.OpenText(stream, System.Text.Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
                    words.Add(trimmed);
            }

            if (words.Count > 0)
                return (words, false);
        }

        Trace.TraceWarning(
            "Rowles analysis: no Chinese lexicon was found, so 'zh' uses a 41-word built-in list. " +
            "Register one with AnalyserFactory.UseLexicon, for example the Rowles.LeanCorpus.Chinese pack.");

        // Minimal fallback for applications that do not install the optional lexicon.
        return (new[]
        {
            "的", "一", "是", "在", "不", "了", "有", "和", "人", "这",
            "中", "大", "为", "上", "个", "国", "我", "以", "要", "他",
            "我们", "中国", "他们", "自己", "可以", "没有", "什么", "如果",
            "因为", "所以", "但是", "已经", "就是", "这个", "那个", "还是",
            "中华", "人民", "共和国", "华人", "世界"
        }, true);
    }

    private static string? FindDefaultPath()
    {
        string? current = AppContext.BaseDirectory;
        while (current is not null)
        {
            string candidate = Path.Combine(current, "lexicons", "chinese-dict.txt");
            if (LexiconFiles.Exists(candidate))
                return candidate;
            current = Path.GetDirectoryName(current);
        }

        return null;
    }
}
