# Publishing a Yeti game

One command turns a Yeti game into a ready-to-ship client per OS and a headless server. The work is done
by **Yeti.Build**, a build-time-only package of MSBuild props and targets: no runtime code, and nothing of it ships
with the game. Games from the templates reference it already; the samples import it from `src/Yeti.Build/build/`.

## The command

| Where | Command |
|---|---|
| A game from a template | Windows: `publish.cmd [flags]`. Linux: `bash publish.sh [flags]` |
| A sample in this repo | Windows: `samples\publish.cmd <Platformer\|Sandbox3D\|Bounce\|Forest\|Wildwood> [flags]`. Elsewhere: `bash samples/publish.sh ...` |
| The Yeti editor | **Game > Publish...**: platforms, version, asset pack, server, Docker and output folder; the output goes to the Output panel |
| Anything else | `dotnet msbuild <Game>.Client/<Game>.Client.csproj -restore -t:YetiPublish -p:...` |

`publish.cmd` runs `publish.ps1` with `powershell -NoProfile -ExecutionPolicy Bypass`, so it works where the
execution policy blocks scripts; from a PowerShell prompt that allows scripts, `./publish.ps1` takes the same flags.
The scripts are thin wrappers that turn flags into properties for the `YetiPublish` target. The logic lives in that
one MSBuild target rather than in two shell scripts or a `dotnet` tool: MSBuild runs the same on Windows and
Linux, needs nothing beyond the .NET SDK, and is what the editor calls too.

| Flag | Property | Default |
|---|---|---|
| `--rid <rid>` (repeat, or `a,b`) | `YetiRids` (`YetiServerRids` for servers) | `win-x64` and `linux-x64` |
| `--version <v>` | `YetiAppVersion`; it beats a `<Version>` in the project | the project's `Version` |
| `--pack-assets` | `YetiAssetPack=zip` | `none` (loose files) |
| `--no-server` / `--no-client` | `YetiPublishServer=false` / `YetiPublishClient=false` | both |
| `--zip` | `YetiZip=true` | off |
| `--docker` | `YetiDocker=true` | off |
| `--output <dir>` | `YetiDistDir` | `dist/` next to the game (`<repo>/dist` for samples) |
| `-c <config>` | `YetiConfiguration` | `Release` |
| `--prop Name=value` (or `-p:Name=value`) | any property below, or `YetiPublishArgs` (extra `dotnet publish` arguments) | |

- **Versions need a dot** (`1.0`, `1.2.0-beta`): the scripts refuse `--version 2`. PowerShell turns an unquoted
  `1.10` typed at its own prompt into the number 1.1, so `publish.ps1` refuses numbers too and asks for quotes:
  `./publish.ps1 --version '1.10'`. Through `publish.cmd` or `bash`, `1.10` stays text.
- **Properties reach every publish:** `YetiPublish` hands the command line's properties to each inner
  `dotnet publish`, except the ones it sets itself, so `--prop YetiServerPort=9000` or `--prop SelfContained=false`
  apply to the client and the server.
- PowerShell splits `-p:Name=value` into two arguments; the script joins them again. `--prop Name=value` avoids the
  question.

The client is the project the target runs on; the server defaults to `../<Game>.Server/<Game>.Server.csproj`
(`YetiClientProject`, `YetiServerProject` and `YetiGameName` override them).

## Output

```
dist/
  MyGame-1.0.0-win-x64/            MyGame.Client.exe, SDL3.dll, raylib.dll, the .NET runtime, assets/ or assets.yetipak
  MyGame-1.0.0-linux-x64/          MyGame.Client, libraylib.so, ...
  MyGame.Server-1.0.0-linux-x64/   MyGame.Server, no graphics libraries, Dockerfile
  MyGame.Server-1.0.0-win-x64/
  MyGame-1.0.0-win-x64.zip         with --zip, one per folder
```

Each folder is deleted and published again from scratch. A small 3D game takes
about 120 MB for Windows and 145 MB for Linux, and a server about 90 MB. Most of that is the .NET runtime.

## Publish defaults

They apply to any `dotnet publish -r <rid>` of a project that imports Yeti.Build, not only through the command.

| Setting | Default | Override |
|---|---|---|
| Self-contained (no .NET needed on the target machine) | on with a RID | `-p:SelfContained=false` |
| ReadyToRun (precompiled: faster start, fewer JIT hitches) | on with a RID | `-p:PublishReadyToRun=false` |
| Trimming | **off** | `-p:PublishTrimmed=true`, at your own risk |
| Resource languages | `en` only | `-p:SatelliteResourceLanguages=` |
| XML API docs in the output | left out | `-p:PublishDocumentationFile=true` |
| Hot reload in the published game | off (recorded in `runtimeconfig.json`) | `-p:YetiHotReload=true` or `auto`, or `AssetConfig.HotReload` |
| All of the above | | `-p:YetiPublishDefaults=false` restores the SDK's defaults |

**No paths of your machine.** The compiler normally writes the full path of every source file into the `.dll` and `.pdb`
files. `YetiPublish` (the scripts and the editor) replaces them: your game's folder becomes `/_/` and an engine checkout
`/yeti/`, so a crash report says `/_/MyGame.Client/Program.cs:line 12`. Set `PathMap` or `EnableSourceLink` yourself to
change that. A plain `dotnet publish` doesn't do this.

**Games that use Yeti.Build as a package** (the templates' default): NuGet restores a project without the props its
packages bring, so a plain `dotnet publish -r <rid>` restores for a framework-dependent build and then fails with
NETSDK1112 once the self-contained default applies. Add `--self-contained -p:PublishReadyToRun=true` to such a command,
or publish through `publish.cmd`/`publish.sh` or the editor: `YetiPublish` passes `-p:SelfContained=true
-p:PublishReadyToRun=true` to each publish itself. For the same reason, turn a default off on the command line
(`-p:SelfContained=false`), not with a property in the project file, which those arguments override.

**Why trimming is off:** the ECS discovers component types by scanning assemblies, scenes and scripts create
components, scripts and data assets by type name and set their fields by reflection, and the network codec reflects
over replicated fields. The trimmer can't see those uses, so a trimmed game loses types it needs at run time.

**Native libraries.** A client folder holds SDL3 and its shader compilers (native Vulkan and SDL3 use them), the Vulkan
memory allocator, and raylib (audio, image and font decoding, and the OpenGL fallback). A RID-specific publish copies
only that platform's files. The player needs a GPU driver with Vulkan, or OpenGL 3.3 as the last resort. On Linux,
raylib's library needs `libX11.so.6`. See [Choosing a backend](guides/backends.md#packaging-and-rids).

## Asset packs

`--pack-assets` zips the published `assets/` folder into `assets.yetipak` next to the executable and deletes the loose
files. At run time the asset server finds it by itself: when `AssetConfig.Files` isn't set and the pack exists, it
reads through a `ZipFileProvider` mounted at `<exe folder>/assets`, and logs `Reading assets from the pack ...`.

- **Debug builds:** when an `assets/` folder sits next to the pack, loose files win (the disk is layered over it).
- **Turn it off:** `AssetConfig.PackFile = ""`. **Another file name:** `-p:YetiAssetPackFile=data.pak` (recorded in
  `runtimeconfig.json`, so the runtime follows it) or `AssetConfig.PackFile`. **Another folder:** `-p:YetiAssetFolder=`.
- **Full control:** set `AssetConfig.Files` (for example a `LayeredFileProvider` for mods over the pack).
- A publish without a pack deletes a stale `assets.yetipak` from the same folder.
- **Reproducible:** entries are sorted by path (ordinal, `/` separators) and share one time stamp, `SOURCE_DATE_EPOCH`
  when it is set, else 1980-01-01. Already-compressed files are stored as they are (`YetiZipStoredExtensions`, default
  `.png;.jpg;.jpeg;.ogg;.mp3;.glb;.zip;.yetipak;.ktx2`; KTX2 is stored so texture streaming can read mip ranges from
  the pack); everything else, `.wav` included, is deflated. The same assets give
  a byte-identical pack on the same OS (the zip header records the OS it was made on). `--zip` folders are made the
  same way.
- **Incremental:** a plain `dotnet publish` rewrites the pack only when an asset is newer than it or the list of
  assets changed (kept in `obj/`).

## Asset import

Before the pack is written, `YetiImportAssets` runs the `yeti-import` tool over the published `assets/` folder:
textures become block-compressed KTX2 (`YetiTextureCompression=bc`, the 3D template's default; the 2D and net templates
use `none`), FBX models become GLB, each product replaces its source, sidecars are removed, and
`assets/.yeti/imports.json` redirects each source's key to its product. The import cache (`.yeti/import-cache` next to
`yeti.project.json`) makes a second publish encode nothing. Settings: `YetiTextureCompression`, `YetiTextureMinSize`
(64), `YetiImportAssets` (`false` for headless servers), `YetiImportFbx`, `YetiImportCacheDir`, and
`<YetiTexture Include="..." Compression="none" />` items. The tool comes from the `Yeti.Import` package, which the
templates reference for its build files only. Details: [Textures and import](guides/textures-and-import.md#the-publish-step).

## Steam builds

`-p:YetiSteamSdk=<your Steamworks SDK folder>` copies Valve's `steam_api` for each RID (`win64`, `linux64` in
`redistributable_bin`) into the publish output, and fails clearly when the SDK or the file is missing. Valve's files
never enter Yeti's repository, packages or CI artifacts. `steam_appid.txt` is left out of every publish unless
`YetiSteamAppIdFile=true`, and a headless server's publish rejects `steam_api` unless `YetiSteamServer=true`. Details:
[Steam](guides/steam.md#publishing-a-steam-build).

## Servers and Docker

A server project sets `<YetiHeadless>true</YetiHeadless>`. Its publish then fails if raylib, ImGui, GLFW,
`Yeti.Client`, `Yeti.Editor` or a client backend (`Yeti.Backend*`) reach the output, and a Linux publish writes a `Dockerfile` next to
the server, plus a `.dockerignore` that keeps the Dockerfile out of the image. That Dockerfile copies the folder into
`mcr.microsoft.com/dotnet/runtime-deps:10.0` (`10.0-alpine` for a `linux-musl-*` RID), which has no .NET and no
graphics libraries, runs it as a non-root user, and exposes the UDP port:

```sh
docker build -t mygame.server:1.0.0-linux-x64 dist/MyGame.Server-1.0.0-linux-x64
docker run --rm -p 7777:7777/udp mygame.server:1.0.0-linux-x64 [server args...]
```

`--docker` runs that build for you when a Docker daemon answers `docker info`; otherwise it prints the command and
carries on. Each image is tagged `name:version-<rid>`; with a single Linux server RID it is also tagged
`name:version`. Settings: `YetiServerPort` (7777), `YetiDockerBaseImage`, `YetiDockerUid`, `YetiDockerfileTemplate`,
and `YetiDockerfile=false` to skip the file.

- **The base tag floats:** `runtime-deps:10.0` moves to each new 10.0 patch, so two builds months apart differ. For a
  frozen image, set `YetiDockerBaseImage` to a patch tag or a digest (`...runtime-deps:10.0@sha256:...`).
- **BuildKit:** the Dockerfile uses `COPY --chmod`, which needs BuildKit (the default builder since Docker 23; set
  `DOCKER_BUILDKIT=1` on older versions).
- **The user:** Microsoft's .NET images define `APP_UID` (1654). For another base image the Dockerfile falls back to
  `ARG APP_UID=1654` (`YetiDockerUid`), a numeric id that needs no account in the image. To build the image from source instead, see `deploy/README.md`.
- **Crash reports** (`YetiServerCrashDumps`, default `true`): the Dockerfile makes `/data/crashes`, owned by that
  user, and sets `YETI_CRASH_DIR=/data/crashes` (where Yeti writes its crash reports) and the runtime's
  `DOTNET_DbgEnableMiniDump=1`, `DOTNET_DbgMiniDumpType=1`, `DOTNET_DbgMiniDumpName=/data/crashes/core.%e.%p.%t` and
  `DOTNET_EnableCrashReport=1`, so native crashes leave a dump too. Mount it to keep them:
  `docker run -v /srv/crashes:/data/crashes ...`. `-p:YetiServerCrashDumps=false` comments those lines out. See the
  [Crash reports](guides/crash-reports.md) guide.

## Known limits

- **Windows and Linux only.** There are no macOS, console, phone or web builds.
- **Zips made on Windows** don't keep the Unix execute bit: after unzipping a Linux build, `chmod +x <Game>.Client`.
  The Dockerfile sets it itself.
- **Zips hold the folder's contents**, not the folder itself.
- **No installers, no store uploads, no code signing** for Windows.
- **Asset import formats:** PNG and BMP are imported; JPEG ships as it is. TGA, HDR and PSD
  don't load.
- **Size:** a self-contained build carries the runtime (about 70 MB). `-p:SelfContained=false` makes it small, but the
  target machine then needs the .NET 10 runtime.
- **Cross-publishing** to any RID works from Windows or Linux. The first publish for a RID downloads its runtime pack
  from nuget.org.

## See also

- [Publish a build for Windows and Linux](guides/how-to/publish-a-build.md): the short version.
- [Textures and import](guides/textures-and-import.md#the-publish-step), [Steam](guides/steam.md) and [Crash reports](guides/crash-reports.md).
