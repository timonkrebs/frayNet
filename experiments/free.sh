#!/bin/bash
# free.sh <seconds> <seed> <version>: random programs whose threads run against each other as they like, compared with this version of .NET on this system.
# Every result that it shows has to be among those that Fray finds. One program of each kind at a time, so that the threads really run at the same time.
cd "$(dirname "$0")"; seconds=$1; seed=$2; v=$3; pids=(); mkdir -p out
dotnet build ../dotnet/src/Fray.Rewriter -c Release --nologo -v q -clp:ErrorsOnly || exit 1
for p in DiffSix DiffStreams; do for d in Run Target; do dotnet build $p/$d -c Release --nologo -v q -clp:ErrorsOnly || exit 1; done; done
six() { dotnet DiffSix/Run/bin/Release/net$v.0/Diff6.Run.dll DiffSix/Target/bin/Release/net$v.0/Diff6.Target.dll "$@" f; }
streams() { dotnet DiffStreams/Run/bin/Release/net$v.0/Diff7.Run.dll DiffStreams/Target/bin/Release/net$v.0/Diff7.Target.dll "$@" f; }
six $((seed+1)) $seconds 01234 > out/free1.txt 2>&1 & pids+=($!)
(streams $((seed+2)) $((seconds*3/5)) 01234 > out/free2.txt 2>&1; e=$?; SCHED=Random streams $((seed+3)) $((seconds*2/5)) 5 > out/free3.txt 2>&1 && exit $e) & pids+=($!)
failed=0; for p in "${pids[@]}"; do wait $p || failed=1; done
for f in out/free1.txt out/free2.txt out/free3.txt; do echo "== $f"; cut -c1-700 $f | tail -${LINES_:-60}; done
exit $failed
