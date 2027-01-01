#!/bin/bash
# patience.sh <minutes>: how often does it look as if it had been in vain to wait for a slow call? Runs the tests about that with a copy of Fray that
# writes it down. Needs $VERSIONS, e.g. "8 10 11".
set -u
P=$(command -v python3 || command -v python); D=$(cd "$(mktemp -d)" && pwd -P); cp -r dotnet "$D/dotnet"; "$P" experiments/patience.py patch "$D/dotnet" || exit 1
mkdir "$D/log"; L="$D/log/patience"; command -v cygpath > /dev/null && L=$(cygpath -m "$L")
PATIENCE_LOG="$L" experiments/suite.sh "$D/dotnet" Release "$1" 1 "FullyQualifiedName~SlowCallsAreInTime"; E=$?
"$P" experiments/patience.py sum "$L".*; exit $E
