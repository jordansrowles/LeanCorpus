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

// AbiTool <assembly.dll> <output-directory> [header-name]: checks struct layouts, then writes what the generator left in the assembly.
var text = Assembly.LoadFrom(Path.GetFullPath(args[0])).GetType("NativeAbi.NativeAbiText")!;
if ((string)text.GetMethod("VerifyLayouts")!.Invoke(null, null)! is { Length: > 0 } bad) { Console.Error.WriteLine("struct layouts differ: " + bad); return 1; }
Directory.CreateDirectory(args[1]);
foreach (var (field, file) in new[] { ("Header", args.Length > 2 ? args[2] : "leancorpus.h"), ("Lock", "native-abi.lock"), ("Report", "report.txt"), ("Skipped", "skipped.tsv") })
    File.WriteAllText(Path.Combine(args[1], file), (string)text.GetField(field)!.GetRawConstantValue()!);
return 0;
