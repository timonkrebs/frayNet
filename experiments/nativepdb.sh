#!/bin/bash
# nativepdb.sh: rewrites an assembly whose symbols have each of the formats that the compiler can write on this system.
cd "$(dirname "$0")"; failed=0
dotnet build ../dotnet/src/Fray.Rewriter -c Release --nologo -v q -clp:ErrorsOnly || exit 1
for type in portable full pdbonly embedded none; do
  dotnet build NativePdb -c Release --nologo -v q -clp:ErrorsOnly -p:DebugType=$type -o out/pdb-$type || { failed=1; continue; }
  d=out/pdb-$type; kind() { [ -f $d/NativePdb.pdb ] && head -c 24 $d/NativePdb.pdb | tr -c 'A-Za-z0-9 /+.' '.' || echo "no file"; }
  before=$(kind); out=$(dotnet ../dotnet/src/Fray.Rewriter/bin/Release/net8.0/Fray.Rewriter.dll --in-place $d/NativePdb.dll 2>&1); e=$?
  echo "== $type: exit $e, symbols before: $before, after: $(kind)"; echo "$out" | cut -c1-200
  text=$(dotnet $d/NativePdb.dll 2>&1); echo "$text" | grep -E "^   at P|Unhandled" | cut -c1-160
  [ $e = 0 ] || failed=1
  if [ $type != none ]; then grep -q "P.cs:line 10" <<<"$text" && grep -q "P.cs:line 16" <<<"$text" && grep -q "P.cs(2[0-9]): warning FRAY" <<<"$out" || { echo "LINES ARE MISSING"; failed=1; }; fi
done
exit $failed
