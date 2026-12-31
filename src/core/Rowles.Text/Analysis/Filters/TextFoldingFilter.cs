using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Folding;

namespace Rowles.LeanCorpus.Analysis.Filters;

/// <summary>
/// Folds each word with a <see cref="TextFolding"/>, so that <c>cafe</c> finds <c>café</c>. Put it after
/// <see cref="LowercaseFilter"/>. The analyser that searches a field must have the same folding as the one that
/// filled it.
/// </summary>
public sealed class TextFoldingFilter : ISpanTokenFilter, ITermNormaliser, IReusableAnalysisFilter
{
    private readonly bool _keepOriginal;

    /// <summary>Creates a filter with <see cref="TextFolding.General"/>.</summary>
    public TextFoldingFilter()
        : this(TextFolding.General)
    {
    }

    /// <summary>Creates a filter with a folding of your choice.</summary>
    /// <param name="folding">The rules to use.</param>
    /// <param name="keepOriginal">
    /// Whether a word that changes is also kept as it was, at the same position. An exact search can then prefer it,
    /// and the index gets larger. Use it for indexing only.
    /// </param>
    public TextFoldingFilter(TextFolding folding, bool keepOriginal = false)
    {
        ArgumentNullException.ThrowIfNull(folding);
        Folding = folding;
        _keepOriginal = keepOriginal;
    }

    /// <summary>The rules of this filter.</summary>
    public TextFolding Folding { get; }

    /// <inheritdoc/>
    public void Apply(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, byte[]? payload, ISpanTokenSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var output = new FoldingBuffer(stackalloc char[128]);
        var shortened = new FoldingBuffer(stackalloc char[128]);
        try
        {
            if (!Folding.TryFold(text, ref shortened, ref output))
            {
                sink.Add(text, startOffset, endOffset, type, positionIncrement, payload);
                return;
            }
            sink.Add(output.Written, startOffset, endOffset, type, positionIncrement, payload);
            if (_keepOriginal)
                sink.Add(text, startOffset, endOffset, type, 0, payload);
        }
        finally
        {
            shortened.Dispose();
            output.Dispose();
        }
    }

    /// <inheritdoc/>
    public bool TryNormalise(ReadOnlySpan<char> input, out string normalised)
    {
        normalised = Folding.Fold(input.ToString());
        return normalised.Length > 0;
    }
}
