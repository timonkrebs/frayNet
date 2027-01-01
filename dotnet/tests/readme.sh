#!/usr/bin/env bash
# Does what the README says, with the commands and the code from there: packs the packages, installs
# fray-rewrite in a new solution, lets the build of a test project run it, and runs the tests.
set -euo pipefail

framework=$1 # such as net10.0
root=$(cd "$(dirname "$0")/.." && pwd)
work="$(mktemp -d)/Übung 1"
mkdir "$work"
if command -v cygpath > /dev/null; then
  work=$(cygpath -w "$work") # NuGet does not accept other paths on Windows.
fi
echo "Working in $work"

# Neither the settings nor the packages of whoever runs this are used or changed.
export HOME="$work/home" APPDATA="$work/home" NUGET_PACKAGES="$work/packages"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_UI_LANGUAGE=en
mkdir -p "$HOME" "$work/solution"

# The first code block of the README that contains the text.
snippet() {
  awk -v text="$1" '
    /^```/ { if (inside && index(block, text)) { printf "%s", block; found = 1; exit } inside = !inside; block = ""; next }
    inside { block = block $0 "\n" }
    END { exit !found }' <(tr -d '\r' < "$root/README.md")
}

fail() { echo "FAILED: $1"; exit 1; }

# Runs a command that may fail and keeps its output, with the same paths on Windows as elsewhere.
run() { ("$@" 2>&1 || true) | tr '\\' '/' > "$work/output.txt"; }

# The output of the last command has to contain every one of the texts.
expect() {
  for text in "$@"; do
    grep -qF -- "$text" "$work/output.txt" || { cat "$work/output.txt"; fail "The output does not contain \"$text\"."; }
  done
}

(cd "$root" && bash -euo pipefail -c "$(snippet 'dotnet pack')")

cd "$work/solution"
# Nobody else may provide these packages.
cat > nuget.config <<'EOF'
<configuration>
  <packageSourceMapping>
    <packageSource key="fray"><package pattern="FrayNet*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
bash -euo pipefail -c "$(snippet 'dotnet tool install')"
dotnet new classlib --output Shop --framework "$framework"
dotnet new xunit --output Shop.Tests --framework "$framework"
rm Shop/Class1.cs Shop.Tests/UnitTest1.cs
dotnet add Shop.Tests reference Shop
add_to_tests() {
  local project; project=$(< Shop.Tests/Shop.Tests.csproj)
  echo "${project%</Project>*}$1</Project>" > Shop.Tests/Shop.Tests.csproj
}
add_to_tests '<ItemGroup><PackageReference Include="FrayNet.Xunit" Version="*" /></ItemGroup>'
cat > Shop/Stock.cs <<'EOF'
namespace Shop;

public class Stock(int count)
{
    private readonly object _gate = new();
    private int _count = count;

    public int Count { get { lock (_gate) return _count; } }

    public void TakeOne()
    {
        lock (_gate)
        {
            if (_count > 0) _count--;
        }
    }

    public void TakeOneOfTheLast()
    {
        if (Count > 0) lock (_gate) _count--;
    }
}
EOF
{
  echo "using Fray.Xunit; using Shop; public class StockTests {"
  snippet NeverSellsTooMuch
  snippet NeverSellsTooMuch | sed 's/NeverSellsTooMuch/SellsTooMuch/; s/TakeOne()/TakeOneOfTheLast()/'
  echo "}"
} > Shop.Tests/StockTests.cs
cat > Shop/Bank.cs <<'EOF'
namespace Shop;

public class Bank
{
    private readonly Dictionary<string, int> _accounts = new();
    private readonly SemaphoreSlim _gate = new(1);

    public int Total => _accounts.Values.Sum();

    public async Task OpenAccountsAsync(params string[] owners)
    {
        await Task.Yield();
        foreach (var owner in owners) _accounts.Add(owner, 1_000);
    }

    public Task CloseAsync() => _gate.WaitAsync();

    public async Task TransferAsync(string from, string to, int amount)
    {
        await _gate.WaitAsync();
        await TransferHastilyAsync(from, to, amount);
        _gate.Release();
    }

    public async Task TransferHastilyAsync(string from, string to, int amount)
    {
        var (first, second) = (_accounts[from], _accounts[to]);
        await Task.Yield();
        (_accounts[from], _accounts[to]) = (first - amount, second + amount);
    }
}
EOF
{
  echo "using Fray.Xunit; using Shop;"
  snippet NoMoneyGetsLost
  snippet NoMoneyGetsLost | sed 's/TransferTests/HastyTransferTests/; s/NoMoneyGetsLost/LosesMoney/; s/TransferAsync/TransferHastilyAsync/'
} > Shop.Tests/TransferTests.cs

echo "Without rewriting, Fray says so."
run dotnet test Shop.Tests
expect "StockTests.NeverSellsTooMuch [FAIL]" "Not rewritten: Shop.dll, Shop.Tests.dll" \
  "TransferTests.NoMoneyGetsLost(amount: 10) [FAIL]" "the assembly Shop was not rewritten with fray-rewrite"

add_to_tests "$(snippet '<Target Name="RewriteForFray"')"

for build in "The build rewrites both assemblies." "Another build without a change does not break them."; do
  echo "$build"
  run dotnet test Shop.Tests
  expect "StockTests.SellsTooMuch [FAIL]" "Fray found" "Expected: 0" \
    "HastyTransferTests.LosesMoney(amount: 10) [FAIL]" "HastyTransferTests.LosesMoney(amount: 100) [FAIL]" \
    "Failed:     3, Passed:     3"
done

echo "Warnings name the right file, whatever it is called."
cat > "Shop/Łódź.cs" <<'EOF'
namespace Shop;

public static class Reminder
{
    public static void Start(WaitHandle signal, WaitOrTimerCallback remind) =>
        ThreadPool.RegisterWaitForSingleObject(signal, remind, null, Timeout.Infinite, true);
}
EOF
# In German, the command line uses another character set on Windows.
run env DOTNET_CLI_UI_LANGUAGE=de dotnet build Shop.Tests
expect "/Übung 1/solution/Shop/Łódź.cs(6): warning FRAY001: System.Threading.ThreadPool is not controlled by Fray"
echo "Everything works."
