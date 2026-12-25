#!/bin/bash
# multitarget.sh: a test project that also runs on .NET Framework, where Fray does not exist. Elsewhere than on Windows, these tests are only built.
cd "$(dirname "$0")"; log=$(mktemp); ./readme.sh net8.0 > "$log" 2>&1 || { tail -20 "$log"; exit 1; }; work=$(sed -n 's/^Working in //p' "$log" | tr -d '\r'); echo "$work"
export HOME="$work/home" APPDATA="$work/home" NUGET_PACKAGES="$work/packages" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_UI_LANGUAGE=en; cd "$work/solution" || exit 1
fail() { cat output.txt; echo "FAILED: $1"; exit 1; }
sed -i.old 's#<TargetFramework>net8.0</TargetFramework>#<TargetFramework>netstandard2.0</TargetFramework><LangVersion>latest</LangVersion>#' Shop/Shop.csproj
sed -i.old 's#<TargetFramework>net8.0</TargetFramework>#<TargetFrameworks>net48;net8.0;net10.0</TargetFrameworks><LangVersion>latest</LangVersion>#; s#<ItemGroup><PackageReference Include="FrayNet.Xunit"#<ItemGroup Condition="'"'\$(TargetFramework)' == 'net48'"'"><Reference Include="System.Net.Http" /></ItemGroup><ItemGroup Condition="'"'\$(TargetFramework)' != 'net48'"'"><PackageReference Include="FrayNet.Xunit"#' Shop.Tests/Shop.Tests.csproj
{ echo '#if NET'; cat Shop.Tests/StockTests.cs; echo '#endif'; } > all.txt; mv all.txt Shop.Tests/StockTests.cs
echo 'using Shop; public class PlainTests { [Fact] public void TakesOne() { var stock = new Stock(1); stock.TakeOne(); Assert.Equal(0, stock.Count); } }' > Shop.Tests/PlainTests.cs
dotnet build Shop.Tests > output.txt 2>&1 && fail "This should not work."
grep -m1 -oE "error FRAY000: .*" output.txt | sed 's/ \[.*//' ; grep -q "was built for .NET Framework 4.8, but Fray needs .NET 8 or later" output.txt || fail "No explanation."
sed -i.old "s#<Target Name=\"RewriteForFray\"#<Target Name=\"RewriteForFray\" Condition=\"'\$(TargetFramework)' != 'net48'\"#" Shop.Tests/Shop.Tests.csproj; cat Shop.Tests/Shop.Tests.csproj
dotnet build Shop.Tests > output.txt 2>&1 || fail "It does not build."
for f in net48 net8.0 net10.0; do
  [ $f = net48 ] && [ "$OS" != Windows_NT ] && continue
  dotnet test Shop.Tests --no-build -f $f > output.txt 2>&1; expected="Failed:     1, Passed:     2"; [ $f = net48 ] && expected="Failed:     0, Passed:     1"
  grep -E "^(Failed|Passed)!" output.txt | cut -c1-140; grep -qF "$expected" output.txt || fail "Wrong results for $f."
done
echo "Everything works."
