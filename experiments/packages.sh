#!/bin/bash
# packages.sh <iterations> <version>...: containers for dependency injection, caches, loggers and more. They are not rewritten.
# Fray must not find anything in the correct examples, has to find the bugs in the others, and must be able to repeat them in a new process.
cd "$(dirname "$0")"; iterations=$1; shift; mkdir -p out; failed=0
dotnet build RealLibs/Tool -c Release --nologo -v q -clp:ErrorsOnly || exit 1
for v in "$@"; do
  t=RealLibs/Tool/bin/Release/net$v.0/RealLibs.dll; echo "== .NET $v"; export REPORTS=out/packages.$v
  # The event loop of Rx calls the test on a thread of its own.
  dotnet $t correct '^(?!RxEventLoop$)' $iterations || failed=1
  dotnet $t bugs . 500 || failed=1
  dotnet $t replay || failed=1
done
exit $failed
