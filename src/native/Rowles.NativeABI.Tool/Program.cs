using System.Reflection;
using System.Text.Json;
using Rowles.NativeABI.Tool;
using Rowles.NativeABI.Tool.Review;

bool json = args.Contains("--json");
bool strict = args.Contains("--strict");
args = args.Where(arg => arg is not ("--json" or "--strict")).ToArray();
Task Print(object value, string message) => Console.Out.WriteLineAsync(json ? JsonSerializer.Serialize(value) : message);

try
{
    if (args is ["accept-review", var candidate, var baseline])
    {
        SemanticLock.Read(candidate);
        File.Copy(candidate, baseline, overwrite: true);
        await Print(new { baseline }, "Accepted " + baseline);
        return 0;
    }
    if (args is not (["header" or "accept", _, _] or ["report", _] or ["verify", _, _, _, _] or ["review", _, _, _, ..]))
        throw new ArgumentException("Use header <assembly> <header>, accept <assembly> <lock>, report <assembly>, verify <assembly> <binary> <header> <lock>, review <assembly> <candidate> <baseline or -> [dependencies...] or accept-review <candidate> <baseline>.");
    if (strict && args[0] != "review") throw new ArgumentException("--strict applies to review.");
    var library = Assembly.LoadFrom(Path.GetFullPath(args[1]));
    var text = library.GetType("Rowles.NativeABI.Runtime.NativeABIText", true)!;
    if (text.GetMethod("VerifyLayouts")!.Invoke(null, null) is string { Length: > 0 } bad)
        throw new InvalidDataException("Struct layouts differ " + bad);
    string Read(string field) => (string)text.GetField(field)!.GetRawConstantValue()!;
    switch (args[0])
    {
        case "review":
            var output = Path.GetFullPath(args[2]);
            if (args[3] != "-" && output.Equals(Path.GetFullPath(args[3]), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Keep the candidate separate from the reviewed baseline.");
            if (strict && args[3] == "-") throw new ArgumentException("Strict review requires a baseline.");
            var previous = args[3] == "-" ? null : SemanticLock.Read(args[3]);
            var rows = SemanticLock.Capture(library, args.Skip(4).Select(path => Assembly.LoadFrom(Path.GetFullPath(path))).ToArray());
            await File.WriteAllLinesAsync(output, rows.Select(pair => pair.Key + "\t" + pair.Value));
            var changes = previous == null ? [] : SemanticLock.Changes(previous, rows).ToArray();
            var limits = rows.Keys.Where(k => k.StartsWith("outside ") || k.StartsWith("unresolved ")).ToArray();
            await Print(new { output, changes, limits }, string.Join("\n", limits.Concat(changes.Select(c => c.ToString()))) + $"\nReview changes {changes.Length}");
            return strict && changes.Length != 0 ? 1 : 0;
        case "report":
            var report = Read("Report");
            var skipped = Read("Skipped");
            var exports = Read("Lock").Split('\n').Where(row => row.Contains("\tint32_t ")).ToArray();
            await Print(new { report, skipped, exports }, report + skipped + string.Join("\n", exports));
            return 0;
        case "verify":
            var contract = (await File.ReadAllTextAsync(args[4])).ReplaceLineEndings("\n");
            if (contract != Read("Lock")) throw new InvalidDataException("Lock differs from generated contract.");
            var header = (await File.ReadAllTextAsync(args[3])).ReplaceLineEndings("\n");
            if (header != Read("Header")) throw new InvalidDataException("Header differs from generated declarations.");
            var errors = BinaryContract.Verify(args[2], header, contract);
            await Print(new { errors }, errors.Length == 0 ? "Native exports match." : string.Join("\n", errors));
            return errors.Length == 0 ? 0 : 1;
        case "accept":
            LockFile.Accept(args[2], Read("Baseline"), Read("Lock"));
            break;
        default:
            await File.WriteAllTextAsync(args[2], Read("Header"));
            break;
    }
    await Print(new { path = args[2] }, args[2]);
    return 0;
}
catch (Exception error)
{
    await Print(new { error = error.Message }, error.Message);
    return 1;
}
