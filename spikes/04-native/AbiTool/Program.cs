using System.Reflection;
// AbiTool <assembly.dll> <output-directory> [header-name]: checks struct layouts, then writes what the generator left in the assembly.
var text = Assembly.LoadFrom(Path.GetFullPath(args[0])).GetType("NativeAbi.NativeAbiText")!;
if ((string)text.GetMethod("VerifyLayouts")!.Invoke(null, null)! is { Length: > 0 } bad) { Console.Error.WriteLine("struct layouts differ: " + bad); return 1; }
Directory.CreateDirectory(args[1]);
foreach (var (field, file) in new[] { ("Header", args.Length > 2 ? args[2] : "leancorpus.h"), ("Lock", "native-abi.lock"), ("Report", "report.txt"), ("Skipped", "skipped.tsv") })
    File.WriteAllText(Path.Combine(args[1], file), (string)text.GetField(field)!.GetRawConstantValue()!);
return 0;
