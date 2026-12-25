"""Changes the unrelated library in one way at a time and checks what the lock file says about it.

Each case: name, file, text to replace, replacement, expected diagnostics (empty means a silent, clean build).
A change that also breaks the C# using it names that compiler error too, so an unrelated one still fails the case."""
import concurrent.futures as cf, tempfile, os, pathlib, re, shutil, subprocess, sys

here = pathlib.Path(__file__).resolve().parent; spikes = here.parent; work = spikes / "out/cases"
M, X = "Model/Zoo.cs", "Native/Exports.cs"
ENUM, FLAGS = "enum Diet { Plants, Meat, Both }", "Flies = 1, Swims = 2, Bites = 4"
FIXED, SIZED = "public int X; public int Y;", "public uint StructSize; public int Count; public long Food;"
CASES = [
    ("nothing changed", M, ENUM, ENUM, ""),
    ("enum: value added at the end", M, ENUM, "enum Diet { Plants, Meat, Both, Fish }", "LCN009"),
    ("enum: value inserted in the middle", M, ENUM, "enum Diet { Plants, Fish, Meat, Both }", "LCN009 LCN010"),
    ("enum: values reordered", M, ENUM, "enum Diet { Meat, Both, Plants }", "LCN010"),
    ("enum: value removed", M, ENUM, "enum Diet { Plants, Meat, Everything = 2 }", "LCN008 LCN009 LCN010"),  # the old number is not reused
    ("enum: stored as a byte", M, ENUM, "enum Diet : byte { Plants, Meat, Both }", "LCN008"),  # functions name the typedef, so only the enum entry sees it
    ("flags: new bit", M, FLAGS, FLAGS + ", Climbs = 8", "LCN009"),
    ("flags: bits renumbered", M, FLAGS, "Flies = 2, Swims = 1, Bites = 4", "LCN008"),
    ("fixed struct: field added", X, FIXED, FIXED + " public int Z;", "LCN008"),
    ("fixed struct: fields swapped", X, FIXED, "public int Y; public int X;", "LCN008"),
    ("sized struct: field added at the end", X, SIZED, SIZED + " public long Water;", "LCN009"),
    ("sized struct: field added, leaving padding", X, SIZED, SIZED + " public int Water;", "LCN007 LCN009"),
    ("sized struct: field inserted", X, SIZED, "public uint StructSize; public int Water; public int Count; public int Pad; public long Food;", "LCN008"),
    ("sized struct: field removed", X, SIZED + " }", "public uint StructSize; public int Count; } file static class Gone { public static long Food; }", "CS0117 LCN008"),
    ("sized struct: field changes type", X, SIZED, SIZED.replace("int Count", "uint Count"), "CS0266 LCN008"),
    ("struct: enum or bool field", X, FIXED, "public int X; public bool Y;", "CS0019 LCN002 LCN008"),
    ("array of a sized struct", X, "ReadOnlySpan<Point> path", "ReadOnlySpan<Stats> path", "CS1061 LCN001 LCN003"),
    ("library status removed", X, ', "cage_locked")', ")", "LCN008"),
]
CONTRACTS = [
    ("default changes", M, "int portions = 3", "int portions = 4", "LCN004"),
    ("declared units change", X, 'Meaning = "seconds"', 'Meaning = "minutes"', "LCN004"),
    ("ownership changes", X, 'alias", Owns = false', 'alias", Owns = true', "LCN004"),
    ("missing ownership", X, '[assembly: NativeContract("zoo_ticket_alias", Owns = false)]', "", "LCN001 LCN003"),
    ("returned type becomes disposable", M, "public sealed class Animal(string name, Diet diet)\n{", "public sealed class Animal(string name, Diet diet) : IDisposable\n{\n    public void Dispose() { }", "LCN001 LCN003"),
    ("C type name changes", X, 'NativeLibrary("zoo")', 'NativeLibrary("zoo", Strip = "Di")', "LCN004 LCN008"),
    ("contract for a missing function", X, '[assembly: NativeContract("zoo_ticket_alias", Owns = false)]', '[assembly: NativeContract("zoo_ticket_alias", Owns = false)]\n[assembly: NativeContract("zoo_typo", Owns = true)]', "LCN001"),
    ("undeclared unit change is invisible", M, "portions * 60", "portions * 60000", ""),
]
env = os.environ | {"DOTNET_ROOT": os.path.expanduser("~/.dotnet"), "MSBUILDDISABLENODEREUSE": "1"}

def make(number, edits):
    folder = work / str(number)
    for part in ("Model", "Native"): shutil.copytree(here / part, folder / part)
    shutil.copy(baseline, folder / "Native")
    project = folder / "Native/ZooNative.csproj"
    text = project.read_text().replace("../../04-native", str(spikes / "04-native"))
    text = re.sub(r"<ProjectReference Include=\"[^\"]*Generator[^>]*/>", f'<Analyzer Include="{spikes}/artifacts/bin/NativeAbi.Generator/release/NativeAbi.Generator.dll" />', text)
    project.write_text(text)
    for file, old, new in edits:
        path = folder / file; source = path.read_text(); assert source.count(old) == 1, (number, old); path.write_text(source.replace(old, new))
    return folder

def dotnet(folder, *arguments):
    return subprocess.run([env["DOTNET_ROOT"] + "/dotnet", *arguments, str(folder / "Native"), "-c", "Release", "-m:1", "-nologo", "-v:q", f"-p:ArtifactsPath={folder}/artifacts"], env=env, capture_output=True, text=True)

def run(item):
    number, (name, file, old, new, expected) = item
    result = dotnet(make(number, [(file, old, new)]), "build")
    output = result.stdout + result.stderr
    codes = " ".join(sorted(set(re.findall(r"LCN\d+", output)) | set(re.findall(r"error (?!LCN)(\w+)", output))))
    first = re.search(r"(?:error|warning) LCN\d+: (.*?) \[/", output)
    # A break must fail the build, and anything else must not.
    failed = result.returncode != 0; right = codes == expected and failed == any(c not in ("LCN009", "LCN010") for c in codes.split())
    return right, f"{'ok  ' if right else 'BAD '} {'stops' if failed else 'builds'} {name:44} {codes or '-':16} {first[1][:110] if first else ''}{'' if right else ' expected ' + expected}"

focused = "--contracts-only" in sys.argv
baseline = spikes / "out/abi-zoo/native-abi.lock" if len(sys.argv) < 3 else pathlib.Path(sys.argv[2])
work = pathlib.Path(tempfile.mkdtemp(prefix="lock-", dir=spikes / "out"))
with cf.ThreadPoolExecutor(3) as pool: results = list(pool.map(run, enumerate(CONTRACTS if focused else CASES + CONTRACTS)))
print("\n".join(line for _, line in results))

if focused: sys.exit(not all(r for r, _ in results))

# A client built before the change must still work with a library that was renumbered and grew.
folder = make("grown", [CASES[2][1:4], CASES[10][1:4]])
dotnet(folder, "publish", "-r", "linux-x64", "-o", str(folder / "lib"))
old = subprocess.run([sys.executable, str(here / "test.py"), str(folder / "lib/zoonative.so"), "24"], capture_output=True, text=True)
print("old client, renumbered and grown library:", old.stdout.strip() or old.stderr.strip()[-300:])
sys.exit(not (all(r for r, _ in results) and old.returncode == 0))
