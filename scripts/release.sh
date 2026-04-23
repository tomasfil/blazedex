#!/usr/bin/env bash
# release.sh — packages BlazeDex.Mcp into a distributable zip + SHA256 checksum.
# Usage: bash scripts/release.sh v0.1.0
# Output: artifacts/publish/blazedex-mcp-v0.1.0-win-x64.zip
#         artifacts/publish/blazedex-mcp-v0.1.0-win-x64.zip.sha256
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR/.."

# --- Argument validation ---
VERSION="${1:?usage: bash scripts/release.sh v0.1.0}"

if [[ ! "$VERSION" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    printf 'error: version argument must match v<major>.<minor>.<patch> (got: %s)\n' "$VERSION" >&2
    exit 2
fi

STRIPPED="${VERSION#v}"
ZIP="blazedex-mcp-${VERSION}-win-x64.zip"
PUBLISH_DIR="artifacts/publish/BlazeDex.Mcp"
OUT_DIR="artifacts/publish"

printf '==> BlazeDex release %s\n' "$VERSION"

# --- Clean prior publish output ---
printf '==> Cleaning artifacts/publish...\n'
rm -rf artifacts/publish

# --- dotnet publish ---
printf '==> Running dotnet publish...\n'
if ! dotnet publish src/BlazeDex.Mcp/BlazeDex.Mcp.csproj \
        -c Release \
        -r win-x64 \
        --self-contained false \
        -o "$PUBLISH_DIR"; then
    printf 'error: dotnet publish failed\n' >&2
    exit 1
fi

# --- Zip using Python 3 (no zip binary on MINGW64) ---
printf '==> Creating zip archive %s...\n' "$ZIP"
(
    cd "$OUT_DIR"
    python3 -c "
import shutil
shutil.make_archive('blazedex-mcp-${VERSION}-win-x64', 'zip', '.', 'BlazeDex.Mcp')
"
)

# --- SHA256 checksum ---
printf '==> Generating SHA256 checksum...\n'
(
    cd "$OUT_DIR"
    sha256sum "$ZIP" > "${ZIP}.sha256"
)

# --- Report ---
printf '\nArtifacts ready:\n'
printf '  %s/%s\n' "$OUT_DIR" "$ZIP"
printf '  %s/%s.sha256\n' "$OUT_DIR" "$ZIP"
printf '\nTo publish:\n'
printf '  gh release create %s %s/%s %s/%s.sha256 --title "BlazeDex MCP %s" --notes ""\n' \
    "$VERSION" "$OUT_DIR" "$ZIP" "$OUT_DIR" "$ZIP" "$VERSION"
