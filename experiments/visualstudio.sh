#!/bin/bash
# visualstudio.sh <framework>: Visual Studio's own MSBuild and test runner do what the README describes.
cd "$(dirname "$0")"; f=$1; log=$(mktemp); ./readme.sh $f | tee "$log"; [ "${PIPESTATUS[0]}" = 0 ] || exit 1; work=$(sed -n 's/^Working in //p' "$log" | tr -d '\r')
where="/c/Program Files (x86)/Microsoft Visual Studio/Installer/vswhere.exe"; "$where" -latest -prerelease | grep -E "displayName|installationVersion|catalog_productDisplayVersion"
msbuild=$("$where" -latest -prerelease -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | tr -d '\r' | head -1); vstest=$("$where" -latest -prerelease -find '**\vstest.console.exe' | tr -d '\r' | head -1); echo "$msbuild"; echo "$vstest"
export HOME="$work\\home" APPDATA="$work\\home" NUGET_PACKAGES="$work\\packages"; cd "$work\\solution" || exit 1
# MSBuild.exe always takes the settings of the real user, who does not know the source of the packages.
sed -i "s#<configuration>#<configuration><packageSources><add key=\"fray\" value=\"$(sed 's/\\/\\\\/g' <<< "$work\\home\\fray-packages")\" /></packageSources>#" nuget.config; cat nuget.config
"$msbuild" Shop -restore -t:Rebuild -v:m -nologo || { echo "It cannot build a project for $f at all."; exit 1; }
"$msbuild" Shop.Tests -restore -t:Rebuild -v:m -nologo | tee build.txt; grep -q "Rewrote .*Shop.Tests.dll" build.txt || { echo "NOT REWRITTEN"; exit 1; }
"$vstest" "Shop.Tests\\bin\\Debug\\$f\\Shop.Tests.dll" | tee test.txt; grep -q "Fray found" test.txt && grep -q "Expected: 0" test.txt && grep -qE "Failed: 1" test.txt && grep -qE "Passed: 1" test.txt || { echo "WRONG RESULT"; exit 1; }
echo "With code coverage:"; MSYS_NO_PATHCONV=1 "$vstest" "Shop.Tests\\bin\\Debug\\$f\\Shop.Tests.dll" /EnableCodeCoverage | tee coverage.txt; grep -q "Fray found" coverage.txt && grep -qE "Failed: 1" coverage.txt && grep -qE "Passed: 1" coverage.txt && grep -q "\.coverage" coverage.txt || { echo "WRONG RESULT WITH CODE COVERAGE"; exit 1; }
echo "Another build and test without a change:"; "$msbuild" Shop.Tests -v:m -nologo; "$vstest" "Shop.Tests\\bin\\Debug\\$f\\Shop.Tests.dll" | grep -E "Total|Passed:|Failed:|Fray found"
