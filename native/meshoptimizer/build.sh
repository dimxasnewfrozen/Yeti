#!/usr/bin/env bash
# Builds libyeti_meshopt (meshoptimizer v1.3 + Yeti's flat wrapper) with the system C++ compiler.
#   Linux (g++):  src/Yeti.Import/runtimes/linux-x64/native/libyeti_meshopt.so
#   macOS (clang++): src/Yeti.Import/runtimes/osx-arm64/native/libyeti_meshopt.dylib (or osx-x64 on Intel)
# Only yeti_meshopt_* is exported (-fvisibility=hidden); libstdc++ and libgcc are linked statically, so the library
# needs nothing beyond libc and libm. Prints the library's SHA-256. Used locally and in CI
# (.github/workflows/build-natives.yml, and before the import tests in ci.yml). Import time only (D-077 A7).
#   bash native/meshoptimizer/build.sh [out-dir]
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../.." && pwd)"
cxx="${CXX:-c++}"
case "$(uname -s)" in
  Linux)  rid="linux-x64"; lib="libyeti_meshopt.so"; extra=(-static-libstdc++ -static-libgcc -Wl,--exclude-libs,ALL -Wl,--build-id=none -Wl,-z,noexecstack) ;;
  Darwin) rid="osx-$( [ "$(uname -m)" = arm64 ] && echo arm64 || echo x64 )"; lib="libyeti_meshopt.dylib"; extra=(-Wl,-install_name,@rpath/libyeti_meshopt.dylib) ;;
  *) echo "unsupported OS: $(uname -s) (use build.ps1 on Windows)" >&2; exit 2 ;;
esac
out="${1:-$root/src/Yeti.Import/runtimes/$rid/native}"
mkdir -p "$out"
"$cxx" -O2 -std=c++11 -shared -fPIC -fvisibility=hidden -fno-exceptions -fno-rtti -DNDEBUG \
  -ffile-prefix-map="$here"=. \
  -o "$out/$lib" "$here/allocator.cpp" "$here/clusterizer.cpp" "$here/meshletutils.cpp" "$here/vcacheoptimizer.cpp" \
  "$here/yeti_meshopt.cpp" -lm "${extra[@]}"
echo "built $out/$lib"
if command -v sha256sum >/dev/null; then echo "sha256 $(sha256sum "$out/$lib" | cut -d' ' -f1)"; else echo "sha256 $(shasum -a 256 "$out/$lib" | cut -d' ' -f1)"; fi
