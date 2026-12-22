# Steam

`Yeti.Steam` connects a game to Steam: achievements and stats, rich presence, the overlay, and cloud saves. It is
optional (add the plugin or don't), works on headless servers, and does nothing harmful when Steam isn't there.

## What ships, and Valve's licence

Steamworks is proprietary, so Yeti makes a narrow exception to its open-source rule:

- **Yeti ships no Valve file.** Valve's library (`steam_api64.dll` on Windows, `libsteam_api.so` on Linux,
  `libsteam_api.dylib` on macOS) is never in Yeti's repository, its NuGet packages or its CI artifacts.
- **You supply it** from your own Steamworks SDK download (`sdk/redistributable_bin`), having accepted Valve's
  Steamworks SDK Access Agreement, and it goes only into your **Steam** builds.
- **The binding is Yeti's own**: `Yeti.Steam.dll` calls 43 functions of Valve's flat C API by P/Invoke. There is no
  third-party Steam binding. Steamworks SDK 1.65 is the tested version.

A published Steam game therefore contains `Yeti.Steam.dll` (Yeti's, MIT) and Valve's library for its platform, and
nothing else from Steam. `steam_appid.txt` is for development only, and a publish leaves it out.

## Publishing a Steam build

Name your Steamworks SDK folder once, and every publish copies Valve's library for its platform into the output:

```sh
dotnet msbuild Game.Client/Game.Client.csproj -restore -t:YetiPublish -p:YetiRids="win-x64;linux-x64" -p:YetiSteamSdk=C:/sdks/steamworks
```

or in the client's project file, read from an environment variable so the path stays on your machine:

```xml
<PropertyGroup>
  <YetiSteamSdk Condition="'$(YetiSteamSdk)' == ''">$(YETI_STEAM_SDK)</YetiSteamSdk>
</PropertyGroup>
```

| RID | Copied from `redistributable_bin/` |
|---|---|
| `win-x64` | `win64/steam_api64.dll` |
| `win-x86` | `steam_api.dll` |
| `linux-x64` | `linux64/libsteam_api.so` |
| `osx-arm64`, `osx-x64` | `osx/libsteam_api.dylib` (inside the `.app`, signed with your identity) |

- `YetiSteamSdk` may name the folder you unzipped the SDK into, its `sdk/` folder, or `redistributable_bin` itself.
- The library goes into the **publish output only**, never `bin/`. Yeti's `.gitignore` keeps Valve's files out of the
  repository, and nothing in Yeti's packages or CI artifacts contains them.
- A missing SDK, a missing file, or a RID Valve has no library for fails the publish with a message that says which.
- `steam_appid.txt` is left out of every publish unless `-p:YetiSteamAppIdFile=true`, as Valve advises: a shipped game
  is started by Steam, which knows the app id.
- Headless servers: a server's publish fails the headless check if `steam_api` reaches it, unless the project sets
  `YetiSteamServer=true` (`tools/check-headless.ps1` checks the same for Yeti's own projects). Servers normally use
  `Yeti.Steam` only for its types and need no library.

## Adding Steam

```csharp
app.AddPlugin(new SteamPlugin(new SteamConfig { AppId = 480 }));   // 480: Valve's test app, Spacewar
```

While developing, put a `steam_appid.txt` containing your app id next to the executable, and have the Steam client
running.

| `SteamConfig` | Default | |
|---|---|---|
| `AppId` | | your Steam app id |
| `RestartIfNotLaunchedBySteam` | on in Release, off in Debug | a game started outside Steam asks Steam to relaunch it and exits |
| `Required` | `false` | when true, missing Steam is an error instead of a warning |
| `StoreInterval` | 10 s | the most often stats are sent; unlocks go out on the next frame |
| `LibraryPath` | the app folder | where Valve's library is |

## Without Steam

No client running, no library, a wrong app id, a dedicated server: the plugin logs one warning and everything keeps
working as a no-op. `Steam.IsAvailable` is false and `Steam.UnavailableReason` says why. The library is loaded only
when the plugin is added, so a server project that references `Yeti.Steam` for its types never loads it.

## Achievements and rich presence

Gameplay code talks to the platform-neutral services in Core, so it doesn't depend on Steam:

```csharp
var achievements = app.Resources.Get<IAchievements>();
achievements.Unlock("ACH_WIN_ONE_GAME");
achievements.SetProgress("ACH_COLLECT_100", collected, 100);   // shows progress; reaching 100 unlocks

app.Resources.Get<IRichPresence>().Set("status", "Exploring the forest");
```

Without the plugin (or without Steam) these are no-ops that log at Debug level. With Steam, `SteamPlugin` replaces
them. A game can insert its own implementation instead, for another store or a local file. Achievement ids are the API
names you define on the Steamworks partner site.

## Stats, the overlay and events

```csharp
var steam = app.Resources.Get<Steam>();
steam.Stats.Set("enemies_defeated", total);     // int or float stats, sent in batches
steam.Stats.Flush();                            // send now (stats are also flushed at shutdown)

steam.Overlay.Activated += open => paused = open;  // Yeti reports it; pausing is your choice
steam.Overlay.Open(SteamOverlayPage.Achievements);
steam.Overlay.OpenStore(dlcAppId);

steam.JoinRequested += (friend, connect) => JoinLobby(connect);
steam.ShutdownRequested += () => SaveAndQuit();
```

Steam's callbacks are pumped once per frame, in `First`. The overlay draws itself; on native Vulkan and SDL3 it needs Steam
to launch the game (Steam's Vulkan layer).

## Cloud saves

The simplest option needs no code: **Steam Auto-Cloud**, set up on the Steamworks partner site, syncs files by path.
Point it at your data directory's `saves` and `settings/input` folders.

For control from code, use `SteamCloudStorage` as the save storage:

```csharp
var local = new FileSaveStorage(SaveGames.GetDefaultDataDirectory("MyGame"));
var app = new App(new AppConfig { Name = "MyGame", SaveStorage = new SteamCloudStorage(local) });
app.AddPlugin(new SteamPlugin(new SteamConfig { AppId = 480 }));
```

- Every value is written locally first, then to Steam Cloud if its key passes the filter. By default that's
  `saves/`, `settings/input/` and `settings/audio.json`. Graphics settings describe the machine, so they stay local.
- When Steam connects, cloud files that are newer than the local copy (or missing locally) are copied down.
- If Steam refuses a write (the app's cloud quota is full), the write throws `IOException` after the local copy is
  saved.
- Until Steam is available, and whenever it isn't, it is just the local storage.

## Testing

`Yeti.Steam` is tested without Steam, against a fake of its native seam, and the publish step against a fake SDK
folder. To try the real thing, use the Platformer sample:

```sh
set YETI_STEAM_SDK=C:\sdks\steamworks          # Linux/macOS: export YETI_STEAM_SDK=...
cd samples/Platformer.Client && dotnet run -- --steam
```

With the Steam client running, `--steam` adds `SteamPlugin` for app 480 (Spacewar). The sample's gameplay always calls
`IAchievements` and `IRichPresence`: reaching a goal unlocks `ACH_WIN_ONE_GAME`, and starting a level sets the
`status` rich presence. Without `--steam` those calls go to the no-op defaults. Its `steam_appid.txt` (480) lets a run
outside Steam initialize; a publish leaves it out.

## See also

- [Publishing](../PUBLISHING.md#steam-builds) and [Settings and rebinding](settings-and-rebinding.md).
- API: [SteamPlugin](xref:Yeti.Steam.SteamPlugin), [SteamConfig](xref:Yeti.Steam.SteamConfig), [Steam](xref:Yeti.Steam.Steam), [SteamOverlay](xref:Yeti.Steam.SteamOverlay), [SteamStats](xref:Yeti.Steam.SteamStats), [SteamCloudStorage](xref:Yeti.Steam.SteamCloudStorage), [IAchievements](xref:Yeti.Platform.IAchievements), [IRichPresence](xref:Yeti.Platform.IRichPresence).
