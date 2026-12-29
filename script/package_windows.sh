#!/usr/bin/env bash
set -euo pipefail
ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
cd "$ROOT_DIR"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

if command -v dotnet >/dev/null 2>&1; then DOTNET=dotnet
elif [[ -x "$HOME/C3PO/Tools/dotnet/dotnet" ]]; then DOTNET="$HOME/C3PO/Tools/dotnet/dotnet"
else echo "Needs the pinned .NET 10 SDK (global.json)." >&2; exit 1; fi
"$DOTNET" --version

VERSION="$(python3 -c 'import xml.etree.ElementTree as E; print(E.parse("src/Housekeeper.Windows/Housekeeper.Windows.csproj").findtext(".//Version"))')"
RUNTIME="$(python3 -c 'import xml.etree.ElementTree as E; print(E.parse("src/Housekeeper.Windows/Housekeeper.Windows.csproj").findtext(".//RuntimeFrameworkVersion"))')"
SHA="$(git rev-parse HEAD)"
DIST_DIR="${HOUSEKEEPER_DIST_DIR:-$ROOT_DIR/dist}"
mkdir -p "$DIST_DIR" "$ROOT_DIR/.build"
STAGE_ROOT="$(mktemp -d "$ROOT_DIR/.build/windows-release.XXXXXXXX")"
NUGET_CACHE="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
RESTORE_ARGS=()
if [[ -n "${HOUSEKEEPER_NUGET_CONFIG:-}" ]]; then RESTORE_ARGS+=(--configfile "$HOUSEKEEPER_NUGET_CONFIG"); fi

python3 script/check_harness.py
node --test script/test_cleanup_ui.mjs
for project in tests/Housekeeper.Core.Tests/Housekeeper.Core.Tests.csproj tests/Housekeeper.Transport.Tests/Housekeeper.Transport.Tests.csproj; do
  "$DOTNET" restore "$project" "${RESTORE_ARGS[@]}"
  "$DOTNET" run --project "$project" -c Release --no-restore
done

build_arch() {
  local rid="$1" label="$2" kind src out zip
  out="$STAGE_ROOT/Housekeeper-Windows-$label"
  zip="$DIST_DIR/Housekeeper-${VERSION}-Windows-${label}.zip"
  [[ ! -e "$zip" ]] || { echo "Refusing to overwrite $zip" >&2; return 1; }
  mkdir "$out"
  local project="src/Housekeeper.Windows/Housekeeper.Windows.csproj"
  local args=(-p:RuntimeIdentifier="$rid" -p:RuntimeIdentifiers="$rid" -p:DisableTransitiveFrameworkReferenceDownloads=true -p:SelfContained=true -p:EnableWindowsTargeting=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:RuntimeFrameworkVersion="$RUNTIME")
  "$DOTNET" restore "$project" "${args[@]}" "${RESTORE_ARGS[@]}"
  "$DOTNET" publish "$project" -c Release --no-restore "${args[@]}" -p:DebugType=none -p:DebugSymbols=false -p:HousekeeperCommit="$SHA" -o "$out"
  cp LICENSE "$out/LICENSE-Housekeeper.txt"
  for kind in microsoft.netcore.app.runtime microsoft.windowsdesktop.app.runtime microsoft.netcore.app.host; do
    src="$NUGET_CACHE/$kind.$rid/$RUNTIME"
    if [[ "$kind" == microsoft.windowsdesktop.app.runtime ]]; then
      # Exact .NET 10.0.16 Desktop packs include LICENSE, not a separate notice file.
      [[ -f "$src/LICENSE" ]] || { echo "Missing exact Windows Desktop license" >&2; return 1; }
      cp "$src/LICENSE" "$out/LICENSE-$kind.txt"
      if [[ -f "$src/THIRD-PARTY-NOTICES.TXT" ]]; then
        cp "$src/THIRD-PARTY-NOTICES.TXT" "$out/THIRD-PARTY-NOTICES-$kind.txt"
      fi
    else
      [[ -f "$src/LICENSE.TXT" && -f "$src/THIRD-PARTY-NOTICES.TXT" ]] || { echo "Missing exact runtime/host notices: $kind.$rid $RUNTIME" >&2; return 1; }
      cp "$src/LICENSE.TXT" "$out/LICENSE-$kind.txt"
      cp "$src/THIRD-PARTY-NOTICES.TXT" "$out/THIRD-PARTY-NOTICES-$kind.txt"
    fi
  done
  cat > "$out/README-Windows.txt" <<README
Housekeeper v${VERSION} for Windows (${label}) — portable developer build
Source commit: ${SHA}
Self-contained supported .NET runtime: ${RUNTIME}

Extract the entire ZIP into its own folder. Housekeeper.exe is the application;
there is no MSI and no additional .NET installation required. This build is
unsigned and has not been validated on a native Windows device. If Windows
blocks the application or warns you, stop and verify the publisher and checksum;
do not bypass operating-system protections. Use a disposable test account and
synthetic files first. Reviewed cleanup items go to quarantine; verify recovery.

Official GitHub & Updates: https://github.com/aghamorad/Housekeeper-Windows
README
  [[ -f "$out/Housekeeper.exe" ]]
  # Select only reviewed EXE, license/notice text and README, no intermediates.
  ( cd "$out" && zip -q "$zip" Housekeeper.exe LICENSE-*.txt THIRD-PARTY-NOTICES-*.txt README-Windows.txt )
}
build_arch win-x64 x64
build_arch win-arm64 arm64
( cd "$DIST_DIR" && python3 - "$VERSION" <<'PY'
import hashlib, pathlib, sys
p=pathlib.Path('SHA256SUMS.txt')
assert not p.exists(), 'Refusing to overwrite checksum manifest'
with p.open('x') as f:
 for arch in ('x64','arm64'):
  n=f'Housekeeper-{sys.argv[1]}-Windows-{arch}.zip'
  with open(n,'rb') as r: h=hashlib.file_digest(r,'sha256').hexdigest()
  f.write(f'{h}  {n}\n')
PY
)
printf 'Verified package staging: %s\n' "$STAGE_ROOT"
