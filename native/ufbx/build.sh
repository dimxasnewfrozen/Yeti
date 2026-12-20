#!/usr/bin/env bash
# Builds libyeti_fbx (ufbx + Yeti's flat wrapper) with the system C compiler.
#   Linux (gcc):  src/Yeti.Import.Fbx/runtimes/linux-x64/native/libyeti_fbx.so
#   macOS (clang): src/Yeti.Import.Fbx/runtimes/osx-arm64/native/libyeti_fbx.dylib (or osx-x64 on Intel)
# Only yeti_fbx_* is exported (-fvisibility=hidden). Prints the library's SHA-256. Used locally and in CI
# (.github/workflows/build-natives.yml, and before the FBX tests in ci.yml).
#   bash native/ufbx/build.sh [out-dir]
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../.." && pwd)"
cc="${CC:-cc}"
case "$(uname -s)" in
  Linux)  rid="linux-x64"; lib="libyeti_fbx.so";    extra=(-Wl,--build-id=none -Wl,-z,noexecstack) ;;
  Darwin) rid="osx-$( [ "$(uname -m)" = arm64 ] && echo arm64 || echo x64 )"; lib="libyeti_fbx.dylib"; extra=(-Wl,-install_name,@rpath/libyeti_fbx.dylib) ;;
  *) echo "unsupported OS: $(uname -s) (use build.ps1 on Windows)" >&2; exit 2 ;;
esac
out="${1:-$root/src/Yeti.Import.Fbx/runtimes/$rid/native}"
mkdir -p "$out"
"$cc" -O2 -std=c99 -shared -fPIC -fvisibility=hidden -DNDEBUG -DUFBX_NO_ASSERT \
  -ffile-prefix-map="$here"=. \
  -o "$out/$lib" "$here/ufbx.c" "$here/yeti_fbx.c" -lm "${extra[@]}"
echo "built $out/$lib"
if command -v sha256sum >/dev/null; then echo "sha256 $(sha256sum "$out/$lib" | cut -d' ' -f1)"; else echo "sha256 $(shasum -a 256 "$out/$lib" | cut -d' ' -f1)"; fi
