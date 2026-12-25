#!/bin/bash
# speed.sh <versions…>: how long some typical tests take with Fray on this system.
cd "$(dirname "$0")"; dotnet build ../dotnet/src/Fray.Rewriter/Fray.Rewriter.csproj -c Release --nologo -v q -clp:ErrorsOnly || exit 1; dotnet build Speed -c Release --nologo -v q -clp:ErrorsOnly || exit 1
for v in "$@"; do dotnet Speed/bin/Release/net$v.0/Speed.dll || exit 1; done
