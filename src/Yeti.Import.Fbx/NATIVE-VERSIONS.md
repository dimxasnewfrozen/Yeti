# yeti_fbx native library

`yeti_fbx` is ufbx plus Yeti's flat C wrapper, built from source (D-075 A3, docs/design/shipping-essentials.md 4.1).

| | |
|---|---|
| ufbx | **v0.23.2**, vendored in `native/ufbx/` (`ufbx.c`, `ufbx.h`, `LICENSE-ufbx`; MIT or Unlicense). Hashes: `native/ufbx/SOURCES.sha256` |
| Wrapper | `native/ufbx/yeti_fbx.c` and `yeti_fbx.h` (MIT, Yeti), ABI 1 (`YETI_FBX_ABI`) |
| win-x64 | MSVC, `/O2 /MT /Brepro`, static CRT: `native/ufbx/build.ps1` |
| linux-x64 | gcc on Ubuntu 22.04 (glibc 2.35), `-O2 -fvisibility=hidden`: `native/ufbx/build.sh` |
| osx | clang through `build.sh`; not built by CI yet (macOS is experimental, D-075) |

**Status (M21 FB1):** the binaries are **not committed**. `src/Yeti.Import.Fbx/runtimes/` is ignored by git. CI builds
them from source before the tests (`ci.yml`), and `build-natives.yml` uploads them with their SHA-256 as artifacts.
Committing CI-built binaries here, with their hashes in this table and a CI step that rebuilds and compares them, is a
follow-up for qa-engineer. Until then, a machine without a C compiler skips the FBX tests, and packages packed on one OS
carry only that OS's library.
