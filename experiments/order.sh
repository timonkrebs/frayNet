#!/bin/bash
# order.sh <runs per case> <version>...: what ends a wait if the signal and an interrupt come right after each other.
cd "$(dirname "$0")"; runs=$1; shift
dotnet build SignalThenInterrupt -c Release --nologo -v q -clp:ErrorsOnly || exit 1
for v in "$@"; do dotnet SignalThenInterrupt/bin/Release/net$v.0/SignalThenInterrupt.dll $runs || exit 1; done
