namespace Rowles.NativeABI.Generator.Model;

internal sealed class Export
{
    public string Symbol;
    public string Identity;         // documentation id of the managed member: the stable key in the lock file
    public string CSignature;       // one-line signature, compared with the lock file
    public string CsCode;
    public string Header;
    public string Origin;           // "written" or "projected"
}
