#!/bin/bash
# shared.sh <framework> <projects> <rounds>: several test projects are built at the same time into the same directory, as in many older solutions.
cd "$(dirname "$0")"; f=$1; n=$2; rounds=$3; log=$(mktemp); ./readme.sh $f > "$log" 2>&1 || { tail -20 "$log"; exit 1; }; work=$(sed -n 's/^Working in //p' "$log" | tr -d '\r'); echo "$work"
export HOME="$work/home" APPDATA="$work/home" NUGET_PACKAGES="$work/packages" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_UI_LANGUAGE=en; cd "$work/solution" || exit 1; failed=0
dotnet new sln --name All > /dev/null; sln=$(ls All.sln*)
for i in $(seq $n); do cp -r Shop.Tests Tests$i; rm -rf Tests$i/bin Tests$i/obj; mv Tests$i/Shop.Tests.csproj Tests$i/Tests$i.csproj; sed -i.old "s/StockTests/StockTests$i/g" Tests$i/StockTests.cs; done
dotnet sln $sln add Shop $(for i in $(seq $n); do echo Tests$i; done) > /dev/null
cat > Directory.Build.props <<'X'
<Project><PropertyGroup><OutputPath>$(MSBuildThisFileDirectory)bin\</OutputPath><AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath></PropertyGroup></Project>
X
dotnet restore $sln > /dev/null || exit 1
for r in $(seq $rounds); do
  rm -rf bin; dotnet build $sln --no-restore --no-incremental > build.txt 2>&1; e=$?; errors=$(grep -E "error|MSB[0-9]+" build.txt | sort -u | head -4 | cut -c1-300)
  t=$(dotnet vstest $(for i in $(seq $n); do echo bin/Tests$i.dll; done) 2>&1); wrong=""; for i in $(seq $n); do grep -q "StockTests$i.SellsTooMuch() in .*StockTests.cs:line" <<< "$t" || wrong="$wrong $i"; done
  echo "round $r: exit $e, $(grep -c 'Rewrote' build.txt) rewritten, $(grep -c 'already been rewritten' build.txt) already done, $(grep -oE 'Failed: +[0-9]+' <<< "$t" | tail -1), $(grep -oE 'Passed: +[0-9]+' <<< "$t" | tail -1), without line numbers:${wrong:- none}"; [ -n "$errors" ] && echo "$errors"
  [ $e = 0 ] && [ -z "$wrong" ] || failed=1
done
exit $failed
