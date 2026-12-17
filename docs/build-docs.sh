#!/usr/bin/env bash
# Builds the docs site (DocFX, D-048) into artifacts/docs. Needs the .NET 10 runtime. Extra arguments go to docfx
# (for example --serve).
#
# `dotnet docfx` picks the newest build in the tool package (net11.0 in docfx 2.82.0), which fails on a machine whose
# newest .NET is a preview or release candidate. This script restores the pinned tool (.config/dotnet-tools.json) and
# runs its net10.0 build directly, the same on every machine and in CI.
#
#   bash docs/build-docs.sh
#   bash docs/build-docs.sh --serve
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
dotnet tool restore
VERSION="$(sed -n '/"docfx"/,/}/s/.*"version": *"\([^"]*\)".*/\1/p' .config/dotnet-tools.json)"
PACKAGES="$(dotnet nuget locals global-packages --list | sed 's/^global-packages: *//' | tr -d '\r')"
DOCFX="$PACKAGES/docfx/$VERSION/tools/net10.0/any/docfx.dll"
[ -f "$DOCFX" ] || { echo "error: no net10.0 build of docfx $VERSION at $DOCFX" >&2; exit 2; }
exec dotnet "$DOCFX" "$ROOT/docs/docfx.json" "$@"
