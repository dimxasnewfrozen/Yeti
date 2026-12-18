#!/usr/bin/env bash
# Docker end to end (M14, the M13 priorities), on Linux with a Docker daemon (CI's `docker` job):
#   1. the Dockerfile that publish writes next to a Linux server (the Bounce sample), built from the published folder;
#   2. deploy/Dockerfile, which builds the same server from source.
# Each image is run, must run as a non-root user, and must exit cleanly (exit code 0, logged shutdown) on `docker stop`
# well within the stop timeout, i.e. on the stop signal rather than the SIGKILL after it.
#
#   bash .github/scripts/docker-e2e.sh            (from anywhere; uses <repo>/dist)
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
STOP_TIMEOUT=10   # docker stop's grace period before SIGKILL
MAX_STOP=8        # a clean stop must take less than this many seconds
export DOCKER_BUILDKIT=1

step() { echo; echo "==> $*"; }
fail() { echo "::error::docker-e2e: $*" >&2; exit 1; }

containers=()
cleanup() { for c in "${containers[@]}"; do docker rm -f "$c" >/dev/null 2>&1 || true; done; }
trap cleanup EXIT

# run_and_stop <image> <name>: start it, check the user, stop it, check the exit.
run_and_stop() {
    local image="$1" name="$2"
    containers+=("$name")
    docker rm -f "$name" >/dev/null 2>&1 || true
    docker run -d --name "$name" "$image" >/dev/null
    # Up and ticking: the server reports once a second.
    for _ in $(seq 1 60); do
        [ "$(docker inspect -f '{{.State.Running}}' "$name")" = true ] || { docker logs "$name" || true; fail "$name stopped by itself"; }
        docker logs "$name" 2>&1 | grep -q "Starting with HeadlessRunner" && break
        sleep 1
    done
    docker logs "$name" 2>&1 | grep -q "Starting with HeadlessRunner" || { docker logs "$name"; fail "$name never started"; }
    sleep 2

    local uid
    uid="$(docker exec "$name" id -u)"
    echo "$name runs as uid $uid (image user: '$(docker inspect -f '{{.Config.User}}' "$image")')"
    [ "$uid" != 0 ] || fail "$name runs as root"

    local start end code
    start=$(date +%s.%N)
    docker stop -t "$STOP_TIMEOUT" "$name" >/dev/null
    end=$(date +%s.%N)
    code="$(docker inspect -f '{{.State.ExitCode}}' "$name")"
    local took
    took=$(awk -v a="$start" -v b="$end" 'BEGIN { printf "%.1f", b - a }')
    echo "$name: docker stop took ${took}s, exit code $code"
    docker logs --tail 5 "$name" 2>&1
    [ "$code" = 0 ] || fail "$name exited with $code on docker stop (137 means it had to be killed)"
    awk -v t="$took" -v m="$MAX_STOP" 'BEGIN { exit !(t < m) }' || fail "$name took ${took}s to stop (limit ${MAX_STOP}s)"
    docker logs "$name" 2>&1 | grep -q "Stopped after" || fail "$name didn't log a clean shutdown"
}

step "Publish the Bounce server for linux-x64 (writes dist/Bounce.Server-<version>-linux-x64/Dockerfile)"
bash "$ROOT/samples/publish.sh" Bounce --no-client --rid linux-x64
SERVER_DIR="$(ls -d "$ROOT"/dist/Bounce.Server-*-linux-x64 | head -1)"
[ -f "$SERVER_DIR/Dockerfile" ] || fail "no Dockerfile in $SERVER_DIR"

step "Build the published folder's image"
docker build -t yeti-bounce-published:ci "$SERVER_DIR"
run_and_stop yeti-bounce-published:ci yeti-bounce-published

step "Build deploy/Dockerfile (the server from source)"
docker build -f "$ROOT/deploy/Dockerfile" -t yeti-bounce-source:ci "$ROOT"
run_and_stop yeti-bounce-source:ci yeti-bounce-source

echo
echo "docker-e2e: PASS"
