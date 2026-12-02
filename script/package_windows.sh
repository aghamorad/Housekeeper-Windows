#!/usr/bin/env bash
set -euo pipefail
ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
export DOTNET_CLI_TELEMETRY_OPTOUT=1

if command -v dotnet >/dev/null 2>&1; then
  DOTNET="dotnet"
elif [[ -x "/Users/morad/C3PO/Tools/dotnet/dotnet" ]]; then
  export DOTNET_ROOT="/Users/morad/C3PO/Tools/dotnet"
  DOTNET="$DOTNET_ROOT/dotnet"
else
  echo "Needs .NET 8 SDK (dotnet)." >&2
  exit 1
fi

VERSION="$(python3 -c "import re; print(re.search(r'<Version>([^<]+)</Version>', open('$ROOT_DIR/src/Housekeeper.Windows/Housekeeper.Windows.csproj').read()).group(1))")"
SHA="$(git -C "$ROOT_DIR" rev-parse --short HEAD 2>/dev/null || echo dev)"
DIST_DIR="$ROOT_DIR/dist"
STAGE_ROOT="$ROOT_DIR/.build/windows-release"
mkdir -p "$DIST_DIR" "$STAGE_ROOT"

python3 "$ROOT_DIR/script/check_harness.py"
"$DOTNET" build "$ROOT_DIR/tests/Housekeeper.Core.Tests/Housekeeper.Core.Tests.csproj" -c Release -t:Rebuild -v:q
"$DOTNET" run --project "$ROOT_DIR/tests/Housekeeper.Core.Tests/Housekeeper.Core.Tests.csproj" -c Release

build_arch() {
  local rid="$1" label="$2"
  local out="$STAGE_ROOT/Housekeeper-Windows-$label"
  rm -rf "$out"
  mkdir -p "$out"
  "$DOTNET" clean "$ROOT_DIR/src/Housekeeper.Windows/Housekeeper.Windows.csproj" -c Release -v:q >/dev/null 2>&1 || true
  "$DOTNET" publish "$ROOT_DIR/src/Housekeeper.Windows/Housekeeper.Windows.csproj" \
    -c Release -r "$rid" --self-contained true \
    -p:EnableWindowsTargeting=true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true \
    -p:DebugType=none -p:DebugSymbols=false \
    -p:HousekeeperCommit="$SHA" \
    -o "$out"

  cat > "$out/README-Windows.txt" <<EOF
Housekeeper v${VERSION} for Windows (Made by Morad)
===================================================

1. Right-click this ZIP -> "Extract All..." to a normal folder.
2. Double-click Housekeeper.exe (if Windows SmartScreen asks, click "More info" -> "Run anyway").
3. Follow the quick 4-step interactive Guide! Nothing is ever permanently deleted — cleaned items move to your personal Housekeeper Quarantine folder.

Official GitHub & Updates: https://github.com/aghamorad/Housekeeper-Windows
EOF

  rm -f "$out"/*.pdb
  local zip="$DIST_DIR/Housekeeper-${VERSION}-Windows-${label}.zip"
  rm -f "$zip"
  ( cd "$out" && zip -q -r "$zip" . )
  echo "Packaged $zip ($(du -h "$zip" | awk '{print $1}'))"
}

build_arch "win-x64" "x64"
build_arch "win-arm64" "arm64"
( cd "$DIST_DIR" && shasum -a 256 Housekeeper-${VERSION}-Windows-*.zip > SHA256SUMS.txt && cat SHA256SUMS.txt )
