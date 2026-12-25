#!/bin/bash
# libraries.sh <processes> <version>...: rewrites all libraries of .NET for this system, and lets the runtime compile every method.
cd "$(dirname "$0")"; mkdir -p out/libraries; failed=0; processes=$1; shift
dotnet build ../dotnet/src/Fray.Rewriter -c Release --nologo -v q -clp:ErrorsOnly || exit 1; dotnet build Libraries -c Release --nologo -v q -clp:ErrorsOnly || exit 1
each() { # <what to do> <version>
  local pids=() p; for p in $(seq 0 $((processes - 1))); do dotnet Libraries/bin/Release/net$2.0/Libraries.dll $1 out/libraries/$2/il out/libraries/$2/rewritten $p $processes > out/libraries/$1.$2.$p.txt 2>&1 & pids+=($!); done
  for p in "${pids[@]}"; do wait $p || failed=1; done; cat out/libraries/$1.$2.?.txt | cut -c1-600 | head -${LINES_:-80}
}
for v in "$@"; do
  directories=(); echo "== .NET $v"
  for f in Microsoft.NETCore.App Microsoft.AspNetCore.App Microsoft.WindowsDesktop.App; do
    d=$(dotnet --list-runtimes | tr -d '\r' | grep "^$f $v\." | tail -1 | sed -E 's/^[^ ]+ ([^ ]+) \[(.*)\]$/\2\/\1/'); [ -n "$d" ] && { directories+=("$d"); echo "$d"; }
  done
  dotnet Libraries/bin/Release/net$v.0/Libraries.dll strip out/libraries/$v/il "${directories[@]}" || failed=1
  each rewrite $v; each jit $v
done
exit $failed
