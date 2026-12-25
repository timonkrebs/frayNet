#!/bin/bash
# run.sh <seconds> <seed> <version>...: compares Fray with this version of .NET on this system, for random programs.
cd "$(dirname "$0")"; seconds=$1; seed=$2; shift 2; failed=0
dotnet build ../dotnet/src/Fray.Rewriter -c Release --nologo -v q || exit 1
for p in DiffHandles DiffInterrupts DiffTasks DiffNew DiffNext DiffSix DiffStreams; do for d in Run Target; do dotnet build $p/$d -c Release --nologo -v q -clp:ErrorsOnly || exit 1; done; done
for p in FuzzExp2 FuzzSteps; do dotnet build $p -c Release --nologo -v q -clp:ErrorsOnly || exit 1; done
compare() { # <directory> <name> <version> <arguments>...
  local out; out=$(dotnet $1/Run/bin/Release/net$3.0/$2.Run.dll $1/Target/bin/Release/net$3.0/$2.Target.dll $seed $seconds "${@:4}" 2>&1) || failed=1
  echo "$out" | grep -A${CONTEXT:-12} MISMATCH | cut -c1-600 | head -${LINES_:-60}; echo "$out" | tail -1 | cut -c1-500; seed=$((seed+1))
}
for v in "$@"; do
  compare DiffHandles Diff $v; compare DiffInterrupts DiffI $v; compare DiffTasks DiffT $v; compare DiffNew DiffN $v; compare DiffNext DiffN $v
  for m in s f; do compare DiffSix Diff6 $v 01234 $m; compare DiffStreams Diff7 $v 01234 $m; done
  for p in FuzzExp2 FuzzSteps; do for e in SWALLOW=1 "HOT=1 NOFINALLY=1"; do echo "$p $e: $(env $e dotnet $p/bin/Release/net$v.0/Fuzz.dll $((seed*1000)) $seconds 2>&1 | cut -c1-300 | head -12)"; done; done
done
exit $failed
