#!/bin/bash
# replays.sh record <version>...: finds the bugs of Fray.TargetCode, replays them and packs everything that others need in order to do the same.
# replays.sh replay <version>...: replays what another system has found.
cd "$(dirname "$0")"; do=$1; shift; failed=0; mkdir -p out
dotnet build Replays -c Release --nologo -v q -clp:ErrorsOnly || exit 1
if [ $do = record ]; then
  dotnet build ../dotnet/tests/Fray.TargetCode -c Release --nologo -v q -clp:ErrorsOnly || exit 1
  T=../dotnet/tests/Fray.TargetCode/bin/Release; pids=()
  for v in "$@"; do mkdir -p out/replays/$v; cp $T/net$v.0/Fray.TargetLibrary.dll out/replays/$v/ 2> /dev/null
    dotnet Replays/bin/Release/net$v.0/Replays.dll explore $T/net$v.0/Fray.TargetCode.dll Replays/names.txt 1 out/replays/$v > out/record.$v.txt 2>&1 & pids+=($!); done
  for p in "${pids[@]}"; do wait $p || failed=1; done
  for v in "$@"; do echo "== $v"; cut -c1-400 out/record.$v.txt | tail -40; done
  tar -czf out/replays.tar.gz -C out replays; ls -l out/replays.tar.gz
else
  tar -xzf out/replays.tar.gz -C out; pids=()
  for v in "$@"; do dotnet Replays/bin/Release/net$v.0/Replays.dll replay out/replays/$v > out/replay.$v.txt 2>&1 & pids+=($!); done
  for p in "${pids[@]}"; do wait $p || failed=1; done
  for v in "$@"; do echo "== $v"; cut -c1-400 out/replay.$v.txt | tail -40; grep -q "bugs replayed exactly" out/replay.$v.txt || failed=1; done
fi
exit $failed
