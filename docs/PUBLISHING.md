# Publishing a Yeti game

One command turns a Yeti game into a ready-to-ship client per OS and a headless server (M13, D-048). The work is done
by **Yeti.Build**, a build-time-only package of MSBuild props and targets: no runtime code, and nothing of it ships
with the game. Games from the templates reference it already; the samples import it from `src/Yeti.Build/build/`.

## The command

| Where | Command |
|---|---|
| A game from a template | `./publish.ps1 [flags]` (Windows PowerShell 5.1 or PowerShell 7) or `bash publish.sh [flags]` |
| A sample in this repo | `samples/publish.ps1 <Platformer\|Sandbox3D\|Bounce> [flags]`, or `samples/publish.sh` |
| The Yeti editor | **Game > Publish...**: platforms, version, asset pack, server, Docker and output folder; the output goes to the Output panel |
| Anything else | `dotnet msbuild <Game>.Client/<Game>.Client.csproj -restore -t:YetiPublish -p:...` |

The scripts are thin wrappers that turn flags into properties for the `YetiPublish` target. The logic lives in that
one MSBuild target rather than in two shell scripts or a `dotnet` tool: MSBuild runs the same on Windows, Linux and
macOS, needs nothing beyond the .NET SDK, and is what the editor calls too.

| Flag | Property | Default |
|---|---|---|
| `--rid <rid>` (repeat, or `a,b`) | `YetiRids` (`YetiServerRids` for servers) | `win-x64` and `linux-x64`; `osx-arm64` on request |
| `--version <v>` | `YetiAppVersion` | the project's `Version` |
| `--pack-assets` | `YetiAssetPack=zip` | `none` (loose files) |
| `--no-server` / `--no-client` | `YetiPublishServer=false` / `YetiPublishClient=false` | both |
| `--zip` | `YetiZip=true` | off |
| `--docker` | `YetiDocker=true` | off |
| `--output <dir>` | `YetiDistDir` | `dist/` next to the game (`<repo>/dist` for samples) |
| `-c <config>` | `YetiConfiguration` | `Release` |
| `-p:Name=value` | any property below, or `YetiPublishArgs` (extra `dotnet publish` arguments) | |

The client is the project the target runs on; the server defaults to `../<Game>.Server/<Game>.Server.csproj`
(`YetiClientProject`, `YetiServerProject` and `YetiGameName` override them).

## Output

```
dist/
  MyGame-1.0.0-win-x64/            MyGame.Client.exe, raylib.dll, the .NET runtime, assets/ or assets.yetipak
  MyGame-1.0.0-linux-x64/          MyGame.Client, libraylib.so, ...
  MyGame.Server-1.0.0-linux-x64/   MyGame.Server, no graphics libraries, Dockerfile
  MyGame.Server-1.0.0-win-x64/
  MyGame-1.0.0-win-x64.zip         with --zip, one per folder
```

Each folder is deleted and published again from scratch. Sizes for the Platformer sample: about 90 MB per client
folder, 85 MB per server folder, and 40 MB zipped. Most of that is the .NET runtime.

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

**Why trimming is off:** the ECS discovers component types by scanning assemblies, scenes and scripts create
components, scripts and data assets by type name and set their fields by reflection, and the network codec reflects
over replicated fields. The trimmer can't see those uses, so a trimmed game loses types it needs at run time.

**Native libraries:** raylib comes from the Raylib-cs package's `runtimes/<rid>/native` folder, and a RID-specific
publish copies the right one next to the executable (`raylib.dll`, `libraylib.so`, `libraylib.dylib`).

## Asset packs

`--pack-assets` zips the published `assets/` folder into `assets.yetipak` next to the executable and deletes the loose
files. At run time the asset server finds it by itself: when `AssetConfig.Files` isn't set and the pack exists, it
reads through a `ZipFileProvider` mounted at `<exe folder>/assets`, and logs `Reading assets from the pack ...`.

- **Debug builds:** when an `assets/` folder sits next to the pack, loose files win (the disk is layered over it).
- **Turn it off:** `AssetConfig.PackFile = ""`. **Another file name:** `-p:YetiAssetPackFile=data.pak` (recorded in
  `runtimeconfig.json`, so the runtime follows it) or `AssetConfig.PackFile`. **Another folder:** `-p:YetiAssetFolder=`.
- **Full control:** set `AssetConfig.Files` (for example a `LayeredFileProvider` for mods over the pack).
- A publish without a pack deletes a stale `assets.yetipak` from the same folder.

## Servers and Docker

A server project sets `<YetiHeadless>true</YetiHeadless>`. Its publish then fails if raylib, ImGui, GLFW,
`Yeti.Client` or `Yeti.Editor` reach the output (AGENTS.md rule 1), and a Linux publish writes a `Dockerfile` next to
the server. That Dockerfile copies the folder into `mcr.microsoft.com/dotnet/runtime-deps:10.0`, which has no .NET
and no graphics libraries, runs it as the image's non-root user, and exposes the UDP port:

```sh
docker build -t mygame.server:1.0.0 dist/MyGame.Server-1.0.0-linux-x64
docker run --rm -p 7777:7777/udp mygame.server:1.0.0 [server args...]
```

`--docker` runs that build for you when a Docker daemon answers `docker info`; otherwise it prints the command and
carries on. Settings: `YetiServerPort` (7777), `YetiDockerBaseImage`, `YetiDockerfileTemplate`, and
`YetiDockerfile=false` to skip the file. To build the image from source instead, see `deploy/README.md`.

## Known limits
- **macOS:** `osx-arm64` builds are produced, but they are neither signed nor an `.app` bundle. Apple silicon refuses
  unsigned native code, so build them on a Mac (the SDK signs ad hoc there) or run `codesign -s - <executable>`.
  Notarization is not covered.
- **Zips made on Windows** don't keep the Unix execute bit: after unzipping a Linux build, `chmod +x <Game>.Client`.
  The Dockerfile sets it itself.
- **Zips hold the folder's contents**, not the folder itself.
- **No installers, no store uploads, no code signing** for Windows.
- **Size:** a self-contained build carries the runtime (about 70 MB). `-p:SelfContained=false` makes it small, but the
  target machine then needs the .NET 10 runtime.
- **Cross-publishing** to any RID works from Windows or Linux. The first publish for a RID downloads its runtime pack
  from nuget.org.
