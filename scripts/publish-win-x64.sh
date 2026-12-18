#!/usr/bin/env bash
set -euo pipefail

if ! command -v dotnet >/dev/null 2>&1; then
  if [ -x "$HOME/.dotnet/dotnet" ]; then
    export PATH="$HOME/.dotnet:$PATH"
  else
    echo "Error: dotnet command not found in PATH or \$HOME/.dotnet" >&2
    exit 1
  fi
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
DIST_DIR="$ROOT_DIR/dist/win-x64"
DIST_PARENT="$(dirname "$DIST_DIR")"

STAGE_DIR="$(mktemp -d)"
NEXT_DIST_DIR=""
BACKUP_DIST_DIR=""

cleanup() {
  if [ -n "$BACKUP_DIST_DIR" ] && [ -d "$BACKUP_DIST_DIR" ]; then
    if [ ! -e "$DIST_DIR" ]; then
      echo "Restoring previous '$DIST_DIR' from backup '$BACKUP_DIST_DIR'..." >&2
      mv "$BACKUP_DIST_DIR" "$DIST_DIR" || true
    else
      rm -rf "$BACKUP_DIST_DIR"
    fi
  fi
  if [ -n "$STAGE_DIR" ] && [ -d "$STAGE_DIR" ]; then
    rm -rf "$STAGE_DIR"
  fi
  if [ -n "$NEXT_DIST_DIR" ] && [ -d "$NEXT_DIST_DIR" ]; then
    rm -rf "$NEXT_DIST_DIR"
  fi
}
trap cleanup EXIT

if [ "${SKIP_TESTS:-0}" = "1" ]; then
  echo "Skipping tests (SKIP_TESTS=1)."
else
  echo "Running tests ($ROOT_DIR/PlaneDesign.sln)..."
  dotnet test "$ROOT_DIR/PlaneDesign.sln"
fi

STAGE_APP_DIR="$STAGE_DIR/app"
STAGE_MCP_DIR="$STAGE_DIR/mcp"
mkdir -p "$STAGE_APP_DIR" "$STAGE_MCP_DIR"

PUBLISH_ARGS=(
  -c Release
  -r win-x64
  -p:PublishProfile=win-x64
  --self-contained true
  -p:PublishSingleFile=true
  -p:IncludeNativeLibrariesForSelfExtract=true
  -p:EnableCompressionInSingleFile=true
  -p:DebugType=embedded
  -p:AllowedReferenceRelatedFileExtensions=none
  -p:EnableWindowsTargeting=true
)

echo "Publishing PlaneDesign.App (Release / win-x64) to staging..."
dotnet publish "$ROOT_DIR/src/PlaneDesign.App/PlaneDesign.App.csproj" \
  "${PUBLISH_ARGS[@]}" \
  -o "$STAGE_APP_DIR"

echo "Publishing PlaneDesign.Mcp (Release / win-x64) to staging..."
dotnet publish "$ROOT_DIR/src/PlaneDesign.Mcp/PlaneDesign.Mcp.csproj" \
  "${PUBLISH_ARGS[@]}" \
  -o "$STAGE_MCP_DIR"

verify_single_exe() {
  local dir="$1"
  local expected_exe="$2"
  local expected_path="$dir/$expected_exe"
  local entries=()

  while IFS= read -r -d '' entry; do
    entries+=("$entry")
  done < <(find "$dir" -mindepth 1 -print0)

  if [ "${#entries[@]}" -ne 1 ] || [ "${entries[0]}" != "$expected_path" ]; then
    echo "Error: Expected only '$expected_path' in '$dir', but found ${#entries[@]} entries:" >&2
    printf '  %s\n' "${entries[@]}" >&2
    return 1
  fi

  if [ ! -f "$expected_path" ] || [ ! -s "$expected_path" ]; then
    echo "Error: '$expected_path' is missing or empty." >&2
    return 1
  fi
}

echo "Verifying staged outputs..."
verify_single_exe "$STAGE_APP_DIR" "PlaneDesign.App.exe"
verify_single_exe "$STAGE_MCP_DIR" "PlaneDesign.Mcp.exe"

mkdir -p "$DIST_PARENT"
NEXT_DIST_DIR="$(mktemp -d "$DIST_PARENT/.win-x64.next.XXXXXX")"
cp "$STAGE_APP_DIR/PlaneDesign.App.exe" "$NEXT_DIST_DIR/PlaneDesign.App.exe"
cp "$STAGE_MCP_DIR/PlaneDesign.Mcp.exe" "$NEXT_DIST_DIR/PlaneDesign.Mcp.exe"

if [ ! -s "$NEXT_DIST_DIR/PlaneDesign.App.exe" ] || [ ! -s "$NEXT_DIST_DIR/PlaneDesign.Mcp.exe" ]; then
  echo "Error: Failed to stage final executables in '$NEXT_DIST_DIR'." >&2
  exit 1
fi

if [ -e "$DIST_DIR" ]; then
  BACKUP_DIST_DIR="$DIST_PARENT/.win-x64.bak.$$"
  rm -rf "$BACKUP_DIST_DIR"
  mv "$DIST_DIR" "$BACKUP_DIST_DIR"
fi

if mv "$NEXT_DIST_DIR" "$DIST_DIR"; then
  NEXT_DIST_DIR=""
  if [ -n "$BACKUP_DIST_DIR" ] && [ -d "$BACKUP_DIST_DIR" ]; then
    rm -rf "$BACKUP_DIST_DIR"
    BACKUP_DIST_DIR=""
  fi
else
  if [ -n "$BACKUP_DIST_DIR" ] && [ -d "$BACKUP_DIST_DIR" ] && [ ! -e "$DIST_DIR" ]; then
    mv "$BACKUP_DIST_DIR" "$DIST_DIR" || true
    BACKUP_DIST_DIR=""
  fi
  echo "Error: Failed to replace '$DIST_DIR'." >&2
  exit 1
fi

echo "Published artifacts in $DIST_DIR:"
ls -lh "$DIST_DIR"
stat -c '%n: %s bytes' "$DIST_DIR/PlaneDesign.App.exe" "$DIST_DIR/PlaneDesign.Mcp.exe"
