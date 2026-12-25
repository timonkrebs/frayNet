#!/bin/bash
# hang.sh <minutes>: the test that did not end once, again and again in new processes for all versions at once, half of the time on a busy machine. Then the same without Fray.
cd "$(dirname "$0")"; mkdir -p out; dotnet build Hang -c Release --nologo -v q -clp:ErrorsOnly || exit 1; dotnet build Wake -c Release --nologo -v q -clp:ErrorsOnly || exit 1
dotnet tool install --global dotnet-stack > /dev/null 2>&1; export PATH="$PATH:$HOME/.dotnet/tools"; dotnet-stack --version
end=$((SECONDS + ${SHORT:-60} * $1)); round=0; failed=0
run() { dotnet Hang/bin/Release/net$1.0/Hang.dll 60 > out/hang.$1.$2.txt 2>&1 || { echo "== round $2, .NET $1"; cat out/hang.$1.$2.txt; echo $1 >> out/hits.txt; }; }
all() { for v in 8 10 11; do run $v $1 & pids="$pids $!"; done; wait $pids; }
while [ $SECONDS -lt $end ]; do
  round=$((round + 1)); pids=
  if [ $((round % 2)) = 0 ]; then exec 3> >(dotnet Hang/bin/Release/net8.0/Hang.dll busy 8); sleep 1; all $round; exec 3>&-; else all $round; fi
done
echo "$round rounds"; for v in 8 10 11; do echo ".NET $v: $(cat out/hang.$v.*.txt | grep -oE 'slowest [0-9]+' | cut -d' ' -f2 | sort -n | tail -3 | tr '\n' ' ') ms were the slowest executions"; done
exec 3> >(dotnet Hang/bin/Release/net8.0/Hang.dll busy 4)
for v in 11 10; do for kind in ring semaphore monitor; do dotnet Wake/bin/Release/net$v.0/Wake.dll ${WAKE:-40} 2 $kind; done; done; exec 3>&-
if [ -e out/hits.txt ]; then sort out/hits.txt | uniq -c; exit 1; fi
