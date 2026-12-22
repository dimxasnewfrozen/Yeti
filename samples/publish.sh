#!/usr/bin/env bash
# Publishes a sample (Platformer, Sandbox3D, Bounce, Forest or Wildwood): a ready-to-ship client per OS and the headless server, in
# <repo>/dist/ (Linux, macOS or Git Bash; needs the .NET 10 SDK). Same flags as a template's publish.sh. A thin
# wrapper over the YetiPublish MSBuild target (Yeti.Build), which does the work the same way on every OS and in the
# Yeti editor (Game > Publish...).
#
#   dist/<Sample>-<version>-<rid>/          the client, self-contained (no .NET install needed)
#   dist/<Sample>.Server-<version>-<rid>/   the server (a Linux one has a Dockerfile)
#
#   --rid <rid>          a RID to publish (repeat it, or a,b). Default: win-x64 and linux-x64. Also: osx-arm64
#   --version <v>        the version, with at least one dot (default: the project's Version)
#   --pack-assets        pack assets/ into assets.yetipak next to the executable
#   --no-server          skip the server            --no-client   skip the client
#   --zip                also zip each folder       --docker      also build the server's Docker image (if Docker runs)
#   --output <dir>       instead of dist/           -c <config>   instead of Release
#   --prop Name=value    any other MSBuild property (see docs/PUBLISHING.md); -p:Name=value works too
#
#   bash samples/publish.sh Platformer --rid linux-x64 --pack-assets
#   bash samples/publish.sh Bounce --no-client --rid linux-x64 --prop YetiServerPort=9000 --docker
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"

usage() { awk 'NR == 1 { next } /^#/ { sub(/^# ?/, ""); print; next } { exit }' "$0"; }
fail() { echo "error: $1 (see bash samples/publish.sh --help)" >&2; exit 2; }
need() { [ $# -ge 2 ] || fail "$1 needs a value"; }

case "${1:-}" in
    -h|--help) usage; exit 0 ;;
    ""|-*)     fail "usage: samples/publish.sh <Platformer|Sandbox3D|Bounce|Forest|Wildwood> [flags]" ;;
esac
PROJECT="$HERE/$1.Client/$1.Client.csproj"
# A sample in a folder of its own (samples/Forest/Forest.Client/...), like a game made from a template.
[ -f "$PROJECT" ] || PROJECT="$HERE/$1/$1.Client/$1.Client.csproj"
[ -f "$PROJECT" ] || fail "no sample client at $PROJECT"
shift

RIDS=""
PROPS=()
while [ $# -gt 0 ]; do
    case "$1" in
        --rid)         need "$@"; RIDS="${RIDS:+$RIDS }${2//,/ }"; shift ;;
        --version)     need "$@"; [[ "$2" == *.* ]] || fail "--version needs a version with at least one dot, such as 1.0.0 (got '$2')"
                       PROPS+=("-p:YetiAppVersion=$2"); shift ;;
        --pack-assets) PROPS+=("-p:YetiAssetPack=zip") ;;
        --no-server)   PROPS+=("-p:YetiPublishServer=false") ;;
        --no-client)   PROPS+=("-p:YetiPublishClient=false") ;;
        --zip)         PROPS+=("-p:YetiZip=true") ;;
        --docker)      PROPS+=("-p:YetiDocker=true") ;;
        --output)      need "$@"; mkdir -p "$2"; PROPS+=("-p:YetiDistDir=$(cd "$2" && pwd)"); shift ;;
        -c)            need "$@"; PROPS+=("-p:YetiConfiguration=$2"); shift ;;
        -h|--help)     usage; exit 0 ;;
        --prop|-p|-p:) need "$@"; PROPS+=("-p:$2"); shift ;;
        -p:*)          PROPS+=("$1") ;;
        *)             fail "unknown argument '$1'" ;;
    esac
    shift
done
[ -n "$RIDS" ] && PROPS+=("-p:YetiRids=$RIDS")

exec dotnet msbuild "$PROJECT" -restore -t:YetiPublish -nologo -tl:off -nodeReuse:false -v:minimal ${PROPS[@]+"${PROPS[@]}"}
