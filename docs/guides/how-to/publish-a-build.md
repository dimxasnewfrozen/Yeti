# Publish a build for Windows and Linux

**You'll have:** a folder per system with your game in it. The player needs no .NET and no installer: they unzip it and start the game.

It works for any game made from a template, from Windows or Linux, for both systems at once.

## 1. Publish

In YetiEditor: **Game > Publish...**, tick `win-x64` and `linux-x64`, type a version and press Publish. Or from the project's folder:

```sh
.\publish.cmd --version 1.0.0 --pack-assets --zip           # Windows
bash publish.sh --version 1.0.0 --pack-assets --zip         # Linux, macOS
```

| Flag | What it does |
|---|---|
| `--version 1.0.0` | Names the folders and stamps the game. It needs at least one dot |
| `--pack-assets` | Puts everything in `assets/` into one file, `assets.yetipak` |
| `--zip` | Also makes a zip of each folder |
| `--no-server` | Leaves out the dedicated server, for a single-player game |
| `--rid win-x64` | Publishes for one system only |

The first publish for a system downloads its .NET runtime, so it takes longer.

## 2. What you get

```text
dist/
  MyGame-1.0.0-win-x64/           MyGame.Client.exe, assets.yetipak, ...
  MyGame-1.0.0-linux-x64/         MyGame.Client, assets.yetipak, ...
  MyGame.Server-1.0.0-win-x64/    the headless server
  MyGame.Server-1.0.0-linux-x64/  the same, with a Dockerfile
```

A client is about 120 to 150 MB, mostly the .NET runtime. Publishing also compresses textures in 3D projects, so the first start is faster and uses less video memory.

## 3. Try it

Start the published game, not the one in `bin/`. It should run from any folder:

```sh
dist\MyGame-1.0.0-win-x64\MyGame.Client.exe
```

For Linux, copy the folder over and run `./MyGame.Client`. If you zipped it on Windows, run `chmod +x MyGame.Client` first, because Windows zips lose that flag.

If the game crashes, it leaves a report in the player's data folder: ask for it ([Crash reports](../crash-reports.md)).

## Common mistakes

- **An asset is missing.** Load assets by a path relative to `assets/`, with the exact upper and lower case. Linux treats `Tree.png` and `tree.png` as two files.
- **`DirectoryNotFoundException` for a file in `assets/`.** Your code reads it with `File.*`, but a packed build has no `assets/` folder. Read it through the asset server instead: `assets.Files.ReadAllBytes(assets.ResolvePath("data/level.bin"))`.
- **A TGA texture doesn't show.** The game can't load them. Use PNG or JPG.
- **It won't start on an old PC.** The game needs a Vulkan driver, or at least OpenGL 3.3. The log says which one it picked ([Choosing a backend](../backends.md#requirements-and-fallback)).
- **Windows warns about an unknown publisher.** Yeti doesn't sign the executable. That needs your own certificate.
- **The Debug tools are missing.** F1 and F2 are in Debug builds only. A publish is a Release build.

## Next

- Everything else (Docker, Steam, macOS bundles, all properties): [Publishing](../../PUBLISHING.md).
- Steam builds and achievements: [Steam](../steam.md).
