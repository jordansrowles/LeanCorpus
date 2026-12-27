using System.Collections.Generic;

namespace Rowles.NativeABI.Generator.Model;

/// <summary>How one managed parameter crosses the boundary.</summary>
internal sealed class Marshalled
{
    public List<NativeParameter> Parameters = new List<NativeParameter>();
    public string Before = "";      // statements that convert to the managed value
    public string Prepare = "";
    public string After = "";       // commit ref and out values only after success
    public string First = "";       // runs before anything else, so it applies to every failure
    public string Always = "";      // stored on success and on failure
    public string Argument;         // expression passed to the managed member
}
