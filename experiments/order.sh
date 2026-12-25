#!/bin/bash
# order.sh <runs per case> <version>...: what ends a wait if the signal and an interrupt come right after each other,
# when the thread has only just begun to wait, and when it has been waiting for a while.
cd "$(dirname "$0")"; runs=$1; shift
for p in EarlySignal SignalThenInterrupt; do dotnet build $p -c Release --nologo -v q -clp:ErrorsOnly || exit 1; done
for v in "$@"; do
  dotnet EarlySignal/bin/Release/net$v.0/EarlySignal.dll $((runs * 20)) || failed=1
  dotnet SignalThenInterrupt/bin/Release/net$v.0/SignalThenInterrupt.dll $runs || failed=1
done
exit ${failed:-0}
