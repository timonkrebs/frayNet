#!/bin/bash
# suite.sh <dotnet dir> <config> <minutes> <copies> [filter]: the whole suite for each of $VERSIONS again and again, several copies at once as in the CI.
# If a copy needs much longer than usual, it prints what all of its threads are doing.
cd "$(dirname "$0")/.."; O=$PWD/experiments/out; mkdir -p $O; root=$(cd "$1" && pwd) || exit 1; tests=$root/tests/Fray.Tests; C=$2; copies=$4; filter=${5:-}; versions=${VERSIONS:-11}; failed=0
for v in $versions; do dotnet build $tests/Fray.Tests.csproj -c $C -f net$v.0 --nologo -v q -clp:ErrorsOnly || exit 1; done
dotnet tool install --global dotnet-stack > /dev/null 2>&1; export PATH="$PATH:$HOME/.dotnet/tools"; dotnet-stack --version
all=$(for v in $versions; do for i in $(seq $copies); do echo $v.$i; done; done)
for i in $all; do mkdir -p $O/run/$i; cp -r $tests/bin/$C/net${i%%.*}.0/. $O/run/$i/; done
stacks() {
  sleep ${PATIENCE:-660}; echo "== still running:"; dotnet-stack ps | tee $O/ps.txt
  for p in $(grep -i testhost $O/ps.txt | awk '{print $1}'); do echo "== stacks of $p"; timeout 60 dotnet-stack report -p $p | tee $O/stacks.$p.txt | head -c 300000; done
}
end=$((SECONDS + ${SHORT:-60} * $3)); round=0
while [ $SECONDS -lt $end ]; do
  round=$((round + 1)); pids=
  for i in $all; do
    dotnet test "$O/run/$i/Fray.Tests.dll" --nologo ${filter:+--filter "$filter"} --blame-hang-timeout ${HANG:-5m} --blame-hang-dump-type none --results-directory "$O/results" > $O/suite.$round.$i.txt 2>&1 & pids="$pids $!"
  done
  stacks & watcher=$!; wait $pids; kill $watcher 2> /dev/null; wait $watcher 2> /dev/null
  for i in $all; do
    f=$O/suite.$round.$i.txt; echo "round $round.$i after $SECONDS s: $(grep -aE '^(Passed|Failed)!|Aborted' $f | tr -s ' \n' ' ')"
    grep -aqE '^Passed!' $f && ! grep -aq 'Aborted' $f || { failed=1; echo "== round $round.$i"; tail -c 12000 $f; }
  done
done
exit $failed
