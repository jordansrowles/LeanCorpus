using System.Collections.Generic;

namespace Rowles.NativeABI.Generator.Model;

/// <summary>How a managed return value crosses the boundary.</summary>
internal sealed class MarshalledReturn
{
    public List<NativeParameter> Parameters = new List<NativeParameter>();
    public bool Handle;
    public List<string> Elements = new List<string>();
    public string Declare = "";
    public string Prepare = "";
    public string Cleanup = "";
    public string Store = "";       // statement storing "value" into the out parameters
    public string Check = "";       // null checks on the out parameters
}
