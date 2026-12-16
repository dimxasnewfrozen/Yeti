#!/usr/bin/env sh
# Builds and runs a Yeti dedicated server without Docker (Linux or macOS; needs the .NET 10 SDK).
#
#   deploy/run-server.sh                                  # samples/Bounce.Server
#   deploy/run-server.sh samples/Platformer.Server
#   deploy/run-server.sh samples/Bounce.Server --ticks 600   # extra args go to the server
#
# The server is published to artifacts/servers/<Name>/ (Release) and run from there, so the SDK's build output
# isn't in the way. Ctrl+C stops it cleanly. Open the server's UDP port (7777 by default) in your firewall.
set -eu

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PROJECT="${1:-samples/Bounce.Server}"
[ $# -gt 0 ] && shift

NAME="$(basename "$PROJECT")"
CSPROJ="$ROOT/$PROJECT/$NAME.csproj"
OUT="$ROOT/artifacts/servers/$NAME"

if [ ! -f "$CSPROJ" ]; then
    echo "error: $CSPROJ not found (pass the project folder relative to the repo root)" >&2
    exit 1
fi

echo "Publishing $PROJECT -> $OUT"
dotnet publish "$CSPROJ" -c Release -o "$OUT" --nologo -v quiet

echo "Starting $NAME"
exec dotnet "$OUT/$NAME.dll" "$@"
