#!/bin/bash
# coverage.sh <framework>: records a bug without code coverage and with that of coverlet and Microsoft, and replays each of them in each way.
cd "$(dirname "$0")"; f=$1; log=$(mktemp); ./readme.sh $f > "$log" 2>&1 || { tail -20 "$log"; exit 1; }; work=$(sed -n 's/^Working in //p' "$log" | tr -d '\r'); echo "$work"
export HOME="$work/home" APPDATA="$work/home" NUGET_PACKAGES="$work/packages" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_UI_LANGUAGE=en; cd "$work/solution" || exit 1; failed=0
body='{ var stock = new Stock(1); var first = new Thread(() => stock.TakeOneOfTheLast()); var second = new Thread(() => stock.TakeOneOfTheLast()); first.Start(); second.Start(); first.Join(); second.Join(); Assert.Equal(0, stock.Count); }'
start="using Fray.Xunit; using Shop; public class StockTests {"; expected=""; replays=""
run() { # <kind of code coverage> <options of dotnet test>
  local kind=$1; shift
  case $kind in plain) set -- "$@";; coverlet) set -- "$@" --collect "XPlat Code Coverage";; microsoft) set -- "$@" --collect "Code Coverage";; esac
  dotnet test Shop.Tests "$@" --results-directory "$work/results-$kind" > "$kind.txt" 2>&1
}
for n in plain coverlet microsoft; do
  echo "$start [FrayFact(ReportDirectory = @\"$work/reports-$n\")] public void SellsTooMuch() $body }" > Shop.Tests/StockTests.cs
  run $n; step=$(grep -m1 -oE 'Found at step [0-9]+' "$n.txt"); r=$(ls "$work/reports-$n/StockTests.SellsTooMuch"); echo "$n: $step, $r, $(find "$work/results-$n" -type f | sed 's/.*\.//' | sort | uniq -c | tr '\n' ' ')"
  [ -n "$step" ] || { tail -20 "$n.txt"; exit 1; }
  expected="$expected$step"$'\n'; replays="$replays [FrayFact(Replay = @\"$work/reports-$n/StockTests.SellsTooMuch/$r\")] public void Of_$n() { SellsTooMuch(); }"
done
echo "$start $replays void SellsTooMuch() $body }" > Shop.Tests/StockTests.cs; dotnet build Shop.Tests -v q > build.txt 2>&1 || { cat build.txt; exit 1; }
expected=$(printf '%s' "$expected" | sort)
for c in plain coverlet microsoft; do
  run $c --no-build; actual=$(grep -oE 'Found at step [0-9]+' "$c.txt" | sort)
  if [ "$actual" = "$expected" ] && grep -q "Failed:     3, Passed:     0" "$c.txt" && ! grep -qi diverge "$c.txt"; then echo "replays with $c: exact"; else echo "replays with $c: WRONG"; grep -iE "Found at step|diverge|^Failed!|^Passed!" "$c.txt"; failed=1; fi
done
exit $failed
