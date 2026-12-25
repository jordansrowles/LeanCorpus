using System.Collections.Generic;

namespace NativeAbi.Generator
{
    /// <summary>One C parameter produced from (part of) a managed parameter.</summary>
    internal sealed class NativeParameter
    {
        public string CType;      // type in the header
        public string CsType;     // blittable type in the export
        public string Name;
    }

    /// <summary>How one managed parameter crosses the boundary.</summary>
    internal sealed class Marshalled
    {
        public List<NativeParameter> Parameters = new List<NativeParameter>();
        public string Before = "";      // statements that convert to the managed value
        public string After = "";       // commit ref and out values only after success
        public string First = "";       // runs before anything else, so it applies to every failure
        public string Always = "";      // stored on success and on failure
        public string Argument;         // expression passed to the managed member
    }

    /// <summary>How a managed return value crosses the boundary.</summary>
    internal sealed class MarshalledReturn
    {
        public List<NativeParameter> Parameters = new List<NativeParameter>();
        public bool Handle;
        public string Store = "";       // statement storing "value" into the out parameters
        public string Check = "";       // null checks on the out parameters
    }

    internal sealed class Export
    {
        public string Symbol;
        public string Identity;         // documentation id of the managed member: the stable key in the lock file
        public string CSignature;       // one-line signature, compared with the lock file
        public string CsCode;
        public string Header;
        public string Origin;           // "written" or "projected"
    }
}
