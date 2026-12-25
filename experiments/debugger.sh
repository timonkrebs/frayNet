#!/bin/bash
# debugger.sh <versions…>: replays a bug under a small debugger that stops at a breakpoint and shows properties of rewritten code, like an IDE.
cd "$(dirname "$0")"; O=$PWD/out/debugger; mkdir -p $O; failed=0
for p in ../dotnet/src/Fray.Rewriter Debugger/Target Debugger/Mini; do dotnet build $p -c Release --nologo -v q -clp:ErrorsOnly || exit 1; done
try() { # <what> <text that has to be in the output> <how often> <arguments of the debugger…>
  local what=$1 text=$2 times=$3 getters=$4 mode=$5 hold=$6 limit=$7; dotnet Debugger/Mini/bin/Release/net10.0/Mini.dll "$getters" $mode $hold $T replay $D $limit > $O/log.txt 2>&1 & local p=$!
  for i in $(seq 100); do sleep 0.5; kill -0 $p 2> /dev/null || break; done
  if kill -0 $p 2> /dev/null; then kill -9 $p; echo "$what: HANGS"; failed=1; tail -20 $O/log.txt; return; fi
  if [ "$(grep -c "$text" $O/log.txt)" = $times ] && grep -q "overdrawn: -" $O/log.txt && { [ $mode = 2 ] || grep -q "overdrawn: -20; divergence: none" $O/log.txt; }; then echo "$what: fine, $(grep -oE 'divergence: .*' $O/log.txt | cut -c1-110)"; else echo "$what: WRONG"; failed=1; head -30 $O/log.txt | cut -c1-250; fi
}
for v in "$@"; do
  T=Debugger/Target/bin/Release/net$v.0/Debug.Target.dll; D=$O/report.$v.$RANDOM; dotnet $T record $D
  try "only a breakpoint" "hit " 0 "" 1 0 60000
  try "a long stop" "holding" 1 "" 1 4000 3000
  for i in 1 2 3; do try "properties" "needs all threads" 12 Plain,Balance,Later,Entries 1 0 60000; done
  try "properties while all threads may run" "hit 1, .* = 10" 2 Plain,Balance 2 0 60000
  for i in 1 2 3; do try "time to the first property" "= " 3 Pause 1 0 60000; echo "  $(grep -oE "= [0-9]+" $O/log.txt | tr -d '= ' | tr '\n' ' ')µs"; done
done
exit $failed
