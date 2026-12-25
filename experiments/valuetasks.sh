#!/bin/bash
# valuetasks.sh <seconds> <seed> <version>: random programs with value tasks of a library that the test completes itself, step by step and all at once, compared with this version of .NET on this system.
cd "$(dirname "$0")"; seconds=$1; seed=$2; v=$3; pids=(); mkdir -p out
dotnet build ../dotnet/src/Fray.Rewriter -c Release --nologo -v q -clp:ErrorsOnly || exit 1
for d in Run Target; do dotnet build DiffStreams/$d -c Release --nologo -v q -clp:ErrorsOnly || exit 1; done
for m in s f; do seed=$((seed+1)); SCHED=Random dotnet DiffStreams/Run/bin/Release/net$v.0/Diff7.Run.dll DiffStreams/Target/bin/Release/net$v.0/Diff7.Target.dll $seed $seconds 5 $m > out/valuetasks-$m.txt 2>&1 & pids+=($!); done
failed=0; for p in "${pids[@]}"; do wait $p || failed=1; done
for m in s f; do echo "== $m"; cut -c1-700 out/valuetasks-$m.txt | tail -${LINES_:-60}; done
exit $failed
