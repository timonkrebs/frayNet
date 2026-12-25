#!/bin/bash
# handles.sh <seconds> <seed> <version>: compares waits for handles, ReaderWriterLockSlim and CountdownEvent with this version of .NET on this system.
cd "$(dirname "$0")"; seconds=$1; seed=$2; v=$3; pids=(); mkdir -p out
dotnet build ../dotnet/src/Fray.Rewriter -c Release --nologo -v q || exit 1
for p in DiffHandles DiffSix; do for d in Run Target; do dotnet build $p/$d -c Release --nologo -v q -clp:ErrorsOnly || exit 1; done; done
for i in 1 2; do dotnet DiffHandles/Run/bin/Release/net$v.0/Diff.Run.dll DiffHandles/Target/bin/Release/net$v.0/Diff.Target.dll $((seed+i)) $seconds > out/handles$i.txt 2>&1 & pids+=($!); done
for m in s f; do dotnet DiffSix/Run/bin/Release/net$v.0/Diff6.Run.dll DiffSix/Target/bin/Release/net$v.0/Diff6.Target.dll $seed $seconds 24 $m > out/six$m.txt 2>&1 & pids+=($!); done
failed=0; for p in "${pids[@]}"; do wait $p || failed=1; done
for f in out/handles1.txt out/handles2.txt out/sixs.txt out/sixf.txt; do echo "== $f"; cut -c1-700 $f | tail -${LINES_:-60}; done
exit $failed
