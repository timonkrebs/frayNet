#!/bin/bash
# blocked.sh <rounds> <version>...: what others can see of a thread that really has to wait.
cd "$(dirname "$0")"; rounds=$1; shift
dotnet build Blocked -c Release --nologo -v q -clp:ErrorsOnly || exit 1
for v in "$@"; do dotnet Blocked/bin/Release/net$v.0/Blocked.dll $rounds; done
