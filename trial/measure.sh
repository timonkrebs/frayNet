
# How do warnings about files with such names look, with and without UseUtf8Encoding?
cat > "Shop/Łódź.cs" <<'X'
namespace Shop;

public static class Warned
{
    public static void Wait() => ThreadPool.RegisterWaitForSingleObject(new AutoResetEvent(false), (_, _) => { }, null, -1, true);
}
X
command -v chcp.com > /dev/null && chcp.com || true
show() { echo "-- $1: $(grep -a 'warning FRAY001' "$2" | head -1 | sed -E 's/^.*tmp\.[A-Za-z0-9]*//' | cut -c1-90)"; grep -a 'warning FRAY001' "$2" | head -1 | grep -a -o 'tmp\..*cs(' | od -An -tx1 | head -4; }
build() {
  dotnet build Shop.Tests --no-incremental "-flp:logfile=$work/msbuild.log;encoding=UTF-8" > "$work/build.txt" 2>&1 || tail -5 "$work/build.txt"
  show "$1, output" "$work/build.txt"; show "$1, log file" "$work/msbuild.log"
}
all() {
  DOTNET_CLI_UI_LANGUAGE=en build "$1, English"
  DOTNET_CLI_UI_LANGUAGE=de build "$1, German"
  (unset DOTNET_CLI_UI_LANGUAGE; build "$1, default language")
}
all "recipe as it is"
sed -i 's/WorkingDirectory="$(OutDir)"/& UseUtf8Encoding="Always"/' Shop.Tests/Shop.Tests.csproj; grep -n "Exec" Shop.Tests/Shop.Tests.csproj
all "with UseUtf8Encoding"
