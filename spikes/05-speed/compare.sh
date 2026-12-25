#!/bin/bash
# compare.sh <index-directory> <rounds>: runs every variant in turn, so a busy host affects all of them alike.
cd "$(dirname "$0")/.."; export DOTNET_ROOT=$HOME/.dotnet
out=out/bench-tuning; rm -rf $out; mkdir -p $out
managed="$DOTNET_ROOT/dotnet artifacts/bin/ManagedBench/release/ManagedBench.dll"
for r in $(seq 1 $2); do
  cut -d' ' -f1 /proc/loadavg >> $out/load
  $managed $1 > $out/jit.$r
  DOTNET_TieredPGO=0 $managed $1 > $out/jit-no-pgo.$r
  out/managed-aot/ManagedBench $1 > $out/managed-aot.$r
  for v in chosen10 speed native-isa speed-isa; do out/bench-$v $1 > $out/$v.$r; done
done
python3 -I - $out $2 <<'P'
import re, sys
out, rounds = sys.argv[1], int(sys.argv[2])
names = ["jit", "jit-no-pgo", "managed-aot", "chosen10", "speed", "native-isa", "speed-isa"]
table, same = {}, {}
for n in names:
    for r in range(1, rounds + 1):
        for line in open(f"{out}/{n}.{r}"):
            m = re.match(r"(.{24}) +([\d.]+) +([\d.]+)  (hits.*)", line)
            if m:
                table.setdefault(m[1].strip(), {}).setdefault(n, []).append((float(m[2]), float(m[3])))
                same.setdefault(m[1].strip(), set()).add(m[4])
print("load", " ".join(open(f"{out}/load").read().split()), "| same results everywhere:", all(len(s) == 1 for s in same.values()))
def show(title, pick):
    print(f"{title:24}" + "".join(f"{n:>13}" for n in names)); ratios = {n: 1.0 for n in names}
    for q, v in table.items():
        best = {n: pick(v[n]) for n in names}; print(f"{q:24}" + "".join(f"{best[n]:13.1f}" for n in names))
        for n in names: ratios[n] *= best[n] / best["jit"]
    print(f"{'geometric mean vs jit':24}" + "".join(f"{ratios[n] ** (1 / len(table)):13.2f}" for n in names))
show("best median, us", lambda v: min(m for m, _ in v))
# On a busy host the fastest sample is the one other processes disturbed least.
show("fastest sample, us", lambda v: min(f for _, f in v))
show("fastest, worst round", lambda v: max(f for _, f in v))
P
