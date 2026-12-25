#!/bin/bash
# paths.sh <framework>: follows the README in directories whose names are unusual, two at a time.
cd "$(dirname "$0")"; root=$PWD/../dotnet; base=$(mktemp -d); export PACKED=$base/packed; failed=0; f=$1
dotnet pack "$root" -c Release -o "$PACKED" --nologo -v q || exit 1
long=$(printf 'a-rather-long-name-%.0s' 1 2 3)
names=("Name with spaces" "Übungen für Zoë" "R&D (2026)" "it's 100% #1" "日本語 – テスト" "a,b=c+d ~e @f" "[x] !y ^z \$HOME" "$long/$long") # The SDK itself cannot cope with braces and quotes.
one() { NAME=$1 ./readme.sh $f > "$base/log.$2" 2>&1; echo "exit $?" >> "$base/log.$2"; }
for ((i = 0; i < ${#names[@]}; i += 2)); do
  for j in $i $((i + 1)); do [ $j -lt ${#names[@]} ] && one "${names[$j]}" $j & done; wait
  for j in $i $((i + 1)); do [ $j -lt ${#names[@]} ] || continue; echo "== ${names[$j]}: $(tail -1 "$base/log.$j")"; [ "$(tail -1 "$base/log.$j")" = "exit 0" ] || { failed=1; tail -60 "$base/log.$j"; }; done
done
exit $failed
