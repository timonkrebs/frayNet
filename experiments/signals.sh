#!/bin/bash
# signals.sh <seconds per case> <version>...: what an interrupt does to Thread.Join, and whether .NET loses interrupts and cancellations.
cd "$(dirname "$0")"; seconds=$1; shift
for p in RealJoin LostSignals; do dotnet build $p -c Release --nologo -v q -clp:ErrorsOnly || exit 1; done
for v in "$@"; do dotnet RealJoin/bin/Release/net$v.0/RealJoin.dll; done
for v in "$@"; do dotnet LostSignals/bin/Release/net$v.0/LostSignals.dll $seconds; done
