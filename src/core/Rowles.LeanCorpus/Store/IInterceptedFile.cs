namespace Rowles.LeanCorpus.Store;

internal interface IInterceptedFile
{
    FileStream File { get; }
    void FlushToDisk();
}
