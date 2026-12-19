#!/usr/bin/env bash
# Package mode end to end (M14, the M13 priorities): the engine and templates as NuGet packages in a local feed, a game
# generated from them with no YetiSource, published with its own publish.sh, and the published server and client run.
#
#   bash .github/scripts/package-e2e.sh [work-dir]          (Linux; CI's `package-e2e` job)
#
# Needs the .NET 10 SDK. The client smoke needs a display: under CI it runs in xvfb-run with Mesa's software OpenGL;
# without DISPLAY (and without xvfb-run) it is skipped with a notice. The game restores into its own NuGet package
# folder, so a cached Yeti package of the same version never stands in for the one packed here.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
WORK="${1:-${RUNNER_TEMP:-${TMPDIR:-/tmp}}/yeti-package-e2e}"  # outside the repo, so its Directory.Packages.props (central package versions) does not apply
FEED="$WORK/feed"
GAME_NAME=PkgGame
GAME="$WORK/$GAME_NAME"
VERSION=1.2.3
RID=linux-x64
# The game restores into its own package folder (set below, after the engine is packed).
GAME_PACKAGES="$WORK/nuget-packages"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

step() { echo; echo "==> $*"; }
fail() { echo "::error::package-e2e: $*" >&2; exit 1; }

rm -rf "$WORK"
mkdir -p "$FEED"

step "Pack the engine and the templates into a local feed"
# PACK_ARGS lets CI reuse its Release build (--no-build). Packages land in artifacts/packages (PackageOutputPath).
dotnet pack "$ROOT/Yeti.slnx" -c Release -nologo -v:minimal ${PACK_ARGS:-}
ENGINE_VERSION="$(dotnet msbuild "$ROOT/src/Yeti.Core/Yeti.Core.csproj" -getProperty:Version -nologo | tr -d '\r')"
cp "$ROOT/artifacts/packages/"*."$ENGINE_VERSION".nupkg "$FEED/"
for id in Yeti.Core Yeti.Backend Yeti.Backend.Raylib Yeti.Client Yeti.Editor Yeti.Physics2D Yeti.Build Yeti.Templates; do
    [ -f "$FEED/$id.$ENGINE_VERSION.nupkg" ] || fail "$id.$ENGINE_VERSION.nupkg wasn't packed"
done

export NUGET_PACKAGES="$GAME_PACKAGES"

step "Generate $GAME_NAME from the packed yeti-2d template (packages, no YetiSource)"
HIVE="$WORK/template-hive"
dotnet new install "$FEED/Yeti.Templates.$ENGINE_VERSION.nupkg" --debug:custom-hive "$HIVE"
dotnet new yeti-2d -n "$GAME_NAME" -o "$GAME" --YetiVersion "$ENGINE_VERSION" --debug:custom-hive "$HIVE"
grep -q "<YetiSource></YetiSource>" "$GAME/Directory.Build.props" || fail "the game has a YetiSource"
cat > "$GAME/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$FEED" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Yeti.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF

step "Publish it: bash publish.sh --rid $RID --version $VERSION --pack-assets"
(cd "$GAME" && bash publish.sh --rid "$RID" --version "$VERSION" --pack-assets)
CLIENT_DIR="$GAME/dist/$GAME_NAME-$VERSION-$RID"
SERVER_DIR="$GAME/dist/$GAME_NAME.Server-$VERSION-$RID"
[ -x "$CLIENT_DIR/$GAME_NAME.Client" ] || fail "no client executable in $CLIENT_DIR"
[ -f "$CLIENT_DIR/assets.yetipak" ] || fail "no assets.yetipak in $CLIENT_DIR"
[ ! -d "$CLIENT_DIR/assets" ] || fail "loose assets left next to the pack in $CLIENT_DIR"
[ -x "$SERVER_DIR/$GAME_NAME.Server" ] || fail "no server executable in $SERVER_DIR"
[ -f "$SERVER_DIR/Dockerfile" ] || fail "no Dockerfile in $SERVER_DIR"
if ls "$SERVER_DIR" | grep -iE 'raylib|imgui|glfw|Yeti\.Client|Yeti\.Editor'; then fail "graphics libraries in the server folder"; fi
# The engine came from the local feed, not a project reference.
find "$NUGET_PACKAGES/yeti.core" -maxdepth 1 -name "$ENGINE_VERSION" | grep -q . || fail "Yeti.Core $ENGINE_VERSION wasn't restored from the feed"

step "Run the published server: --ticks 60"
timeout 60 "$SERVER_DIR/$GAME_NAME.Server" --ticks 60

step "Run the published client: --smoke 2, reading its assets from the pack"
if [ -n "${DISPLAY:-}" ] || command -v xvfb-run >/dev/null; then
    RUNNER=()
    [ -n "${DISPLAY:-}" ] || RUNNER=(xvfb-run -a -s "-screen 0 1280x720x24")
    LOG="$WORK/client-smoke.log"
    (cd "$WORK" && timeout 120 "${RUNNER[@]}" "$CLIENT_DIR/$GAME_NAME.Client" --smoke 2 2>&1 | tee "$LOG")
    grep -q "Reading assets from the pack" "$LOG" || fail "the client didn't read its assets from the pack"
    ls "$WORK"/*-smoke.png >/dev/null 2>&1 || fail "the client wrote no screenshot"
else
    echo "::notice::package-e2e: no display and no xvfb-run; the client smoke was skipped"
fi

step "Reproducible asset pack: the same assets give the same bytes"
HASH1="$(sha256sum "$CLIENT_DIR/assets.yetipak" | cut -d' ' -f1)"
find "$GAME/assets" -type f -exec touch {} + # newer time stamps must not change the pack
(cd "$GAME" && bash publish.sh --rid "$RID" --version "$VERSION" --pack-assets --no-server --output "$WORK/dist2")
HASH2="$(sha256sum "$WORK/dist2/$GAME_NAME-$VERSION-$RID/assets.yetipak" | cut -d' ' -f1)"
echo "first  $HASH1"
echo "second $HASH2"
[ "$HASH1" = "$HASH2" ] || fail "packing the same assets twice gave different bytes"

echo
echo "package-e2e: PASS (server dir: $SERVER_DIR)"
