#!/bin/bash
# real.sh <version>...: what .NET itself does on this system.
cd "$(dirname "$0")"; mkdir -p out
for p in RealMutex RealShared RealHandles RealNamed AbandonOrder StackX; do dotnet build $p -c Release --nologo -v q -clp:ErrorsOnly || exit 1; for v in "$@"; do dotnet $p/bin/Release/net$v.0/$p.dll > out/$p.$v.txt 2>&1; echo "$p $v: exit $?, $(wc -l < out/$p.$v.txt) lines"; done; done
