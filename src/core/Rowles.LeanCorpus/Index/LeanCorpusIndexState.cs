namespace Rowles.LeanCorpus.Index;

/// <summary>Lifecycle state of a <see cref="LeanCorpusIndexHandle"/>.</summary>
public enum LeanCorpusIndexState
{
    /// <summary>The handle is opening its resources.</summary>
    Opening,

    /// <summary>The handle admits operations and searches.</summary>
    Open,

    /// <summary>Close has started: new operations are refused while admitted work drains.</summary>
    Quiescing,

    /// <summary>Admitted work has drained and the writer and directory are being released.</summary>
    Closing,

    /// <summary>Every resource was released. The directory can be opened again.</summary>
    Closed,

    /// <summary>Close failed. Resources may still be owned; see <see cref="LeanCorpusIndexDiagnostics.LastCloseFailure"/>.</summary>
    Faulted,
}
