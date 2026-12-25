using Rowles.NativeABI.Tool;
using Rowles.NativeABI.Tool.Review;
using System.Reflection;
// AbiTool review <library.dll> <candidate.tsv> <baseline.tsv or -> [dependency.dll ...]
if (args.FirstOrDefault() == "review")
{
    if (args.Length < 4) throw new ArgumentException("review needs a library, candidate and baseline (or -).");
    string candidate = Path.GetFullPath(args[2]);
    if (args[3] != "-" && candidate == Path.GetFullPath(args[3]))
        throw new ArgumentException("Keep the candidate separate from the reviewed baseline.");
    var baseline = args[3] == "-" ? null : File.ReadLines(args[3]).Select(line => line.Split('\t', 2))
        .ToDictionary(row => row[0], row => row[1]);
    var library = Assembly.LoadFrom(Path.GetFullPath(args[1]));
    var rows = SemanticLock.Capture(library, args.Skip(4).Select(path => Assembly.LoadFrom(Path.GetFullPath(path))).ToArray());
    File.WriteAllLines(candidate, rows.Select(pair => pair.Key + "\t" + pair.Value));
    var warnings = baseline == null ? [] : SemanticLock.Changes(baseline, rows).ToArray();
    foreach (var warning in warnings) Console.Error.WriteLine("warning ABI review: " + warning);
    Console.WriteLine($"{SemanticLock.Exports(library).Count} exports, {rows.Count} methods, " +
        (baseline == null ? "baseline capture" : $"review warnings {warnings.Length}"));
    return 0;
}

if (args is not ["accept" or "header", _, _])
{
    Console.Error.WriteLine("Use header <assembly> <header.h>, accept <assembly> <native-abi.lock> or review <assembly> <candidate> <baseline or -> [dependencies...]");
    return 1;
}
var text = Assembly.LoadFrom(Path.GetFullPath(args[1])).GetType("Rowles.NativeABI.Runtime.NativeABIText", true)!;
if (text.GetMethod("VerifyLayouts")!.Invoke(null, null) is string { Length: > 0 } bad)
{
    Console.Error.WriteLine("Struct layouts differ: " + bad);
    return 1;
}
string Read(string field) => (string)text.GetField(field)!.GetRawConstantValue()!;
if (args[0] == "accept")
    LockFile.Accept(args[2], Read("Baseline"), Read("Lock"));
else
    File.WriteAllText(args[2], Read("Header"));
return 0;
