#!/bin/bash
# desktop.sh <version>...: a WPF and Windows Forms application, tested with Fray. Only Windows can run it.
cd "$(dirname "$0")"; failed=0; dotnet build ../dotnet/src/Fray.Rewriter -c Release --nologo -v q -clp:ErrorsOnly || exit 1
for v in "$@"; do for c in Debug Release; do
  echo "== .NET $v, $c"; dotnet test Desktop/Tests -c $c -f net$v.0-windows --nologo --logger "console;verbosity=detailed" --blame-hang-timeout 5m --blame-hang-dump-type none || failed=1
done; done; exit $failed
