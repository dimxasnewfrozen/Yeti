# yeti_meshopt native library

`yeti_meshopt` is meshoptimizer plus Yeti's flat C wrapper, built from source (D-077 M23a step A7,
docs/design/native-vulkan.md 2.3). Import time only: `Yeti.Import` builds meshlets with it; no runtime package carries it.

| | |
|---|---|
| meshoptimizer | **v1.3**, from <https://github.com/zeux/meshoptimizer>, tag `v1.3`, commit `9e1f07b159d3cb777f1c67ed31fc11fd117986f4` (2026-09-25). MIT (`native/meshoptimizer/LICENSE-meshoptimizer`, the repository's `LICENSE.md`) |
| Vendored | `meshoptimizer.h`, `allocator.cpp`, `clusterizer.cpp`, `meshletutils.cpp`, `vcacheoptimizer.cpp` from the tag's `src/`, unchanged (LF). Hashes: `native/meshoptimizer/SOURCES.sha256` |
| Wrapper | `native/meshoptimizer/yeti_meshopt.cpp` and `yeti_meshopt.h` (MIT, Yeti), ABI 1 (`YETI_MESHOPT_ABI`) |
| win-x64 | MSVC, `/O2 /MT /GR- /EHs-c- /Brepro`, static CRT: `native/meshoptimizer/build.ps1` |
| linux-x64 | g++ on Ubuntu 22.04 (glibc 2.35), `-O2 -fvisibility=hidden -fno-exceptions -fno-rtti`, libstdc++ static: `native/meshoptimizer/build.sh` |
| osx | clang++ through `build.sh`; built by the macOS CI job for the tests, not released (macOS is experimental, D-075) |

**Status:** like `yeti_fbx`, the binaries are **not committed**. `src/Yeti.Import/runtimes/` is ignored by git; CI builds
them from source before the tests (`ci.yml`), and `build-natives.yml` uploads them with their SHA-256 as artifacts. A
machine without a C++ compiler skips the meshlet import tests, and `yeti-import` there ships `.glb` models without the
meshlet stream (the renderer then builds simpler meshlets at load on the native full tier).
