#!/bin/bash
# files.sh <version>...: how .NET reads files on this system and what Fray makes of it.
cd "$(dirname "$0")"; mkdir -p out; T=../dotnet/tests/Fray.TargetCode
dotnet build $T -c Release --nologo -v q -clp:ErrorsOnly || exit 1; dotnet build Files -c Release --nologo -v q -clp:ErrorsOnly || exit 1
for v in "$@"; do for load in idle busy; do dotnet Files/bin/Release/net$v.0/Files.dll $T/bin/Release/net$v.0/Fray.TargetCode.dll $load || exit 1; done; done
