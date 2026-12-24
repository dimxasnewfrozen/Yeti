# M21 design: shipping essentials

Status: **implemented** (D-075, PR #10, merged 2026-12-20). Originally the M21 design spike; kept as the design record. Author: orchestrator spike. Date: 2026-12-19.

**Scope.** This doc covers six features that any released game needs: settings and rebinding, crash reporting, compressed textures and streaming, FBX import, Steamworks, and macOS. For each one it gives the design, the library options (verified on NuGet and GitHub on 2026-12-19), a recommendation, mergeable steps and risks. It ends with an ordered M21 plan, the approvals the maintainer must give (AGENTS rule 8), and open questions.

**Rules this design keeps:**
- **Rule 2 (SDK boundary):** no third-party type appears in a public Yeti signature. Every library below sits behind Yeti types, referenced with `PrivateAssets="compile"`.
- **Rule 8 (dependencies):** every new library is listed in §8 for approval. Versions are at least two weeks old today. Valve's Steamworks redistributable is proprietary and needs an explicit exception (§5.4).
- **Rule 10 (mechanism, not policy):** the engine provides models, appliers, hooks and an optional default UI. Each default is listed with how a game overrides it. Games own the look, the wording, the upload of crash reports, the achievement list and their quality presets.
- **Rule 1 (headless core):** settings data, input rebinding, crash reporting and `Yeti.Steam` all work on a headless server. Graphics settings, the texture formats and the settings UI stay client-only.

**Recommendation in one paragraph.**
- **Settings and crash reporting:** no new library. Settings extend the existing `Settings<T>`/`ISaveStorage` and `InputActions`; crash reporting uses the BCL plus a P/Invoke to dbghelp on Windows and the runtime's own `createdump` on Linux.
- **Compressed textures:** encode BC7/BC5/BC4 at import time into KTX2 files, with a content-hash cache, using **`BCnEncoder.Net` 2.3.0**. It is managed, MIT OR Unlicense, and runs at build time only, so it never ships in a game. A C# port of **bcdec** (MIT/Unlicense) decodes on the CPU where a GL driver lacks BPTC.
- **FBX:** **ufbx** (MIT/Unlicense, one C file), compiled by our CI behind a small C shim. FBX is converted to `.glb` at import time, so the runtime keeps one model path and the native library doesn't ship in games.
- **Steam:** an optional `Yeti.Steam` with **our own small P/Invoke over Valve's flat C API** (no third-party binding). The game developer supplies Valve's redistributable, and `Yeti.Build` copies it into the published game; Yeti never stores or packages it.
- **macOS:** SDL3's Metal driver with MSL from the `Vortice.SpirvCross` we already ship. Its native library exports the MSL API (checked below). Adds `SDL3-CS.MacOS` 3.4.20, a `.app` bundle in `Yeti.Build`, and a `macos-latest` CI job.

---

## 1. Settings and rebinding

### 1.1 What exists today
- `Settings<T>` (Core, `Yeti.Persistence`) persists any class as JSON through `ISaveStorage`. `AddSettings<T>()` always uses the key `settings.json`, so two settings types would overwrite each other.
- `InputActions`/`InputAction` (Core) define named Button/Axis/Vector2 actions with fluent `Bind(...)` overloads. Bindings are a **private** `Binding` struct, so they can't be listed, edited or saved, which is everything rebinding needs.
- `Window` applies size, fullscreen mode, monitor, vsync and target FPS at the next frame. `WindowConfig.MsaaSamples` and `WindowConfig.Backend` are read once, when the window opens.
- `AudioPlayer` has a bus tree with `SetBusVolume`/`SetBusMuted` and name lookup (`TryGetBus`).
- Game UI (`Yeti.UI`) has buttons, toggles, sliders, text fields, stacks and focus navigation, but no choice or dropdown widget.
- Localization string tables (`Yeti.Localization`, M18) and the frame profiler already exist.

### 1.2 Design: the settings model

Three plain settings classes, each stored under its own key through `Settings<T>`.

| Class | Package (namespace) | Storage key (default) | Notes |
|---|---|---|---|
| `GraphicsSettings` | Yeti.Client (`Yeti.Graphics`) | `settings/graphics.json` | Machine-specific, so it is **not** synced to a cloud by default (§5.3) |
| `AudioSettings` | Yeti.Client (`Yeti.Audio`) | `settings/audio.json` | |
| `InputBindingOverrides` | Yeti.Core (`Yeti.Input`) | `settings/input/<profile>.json` | Headless type. One file per local player profile (`"default"` unless the game names profiles) |

```csharp
// Core: a keyed overload, so the engine's sections never collide with the game's own settings.json.
public static App AddSettings<T>(this App app, string key) where T : class, new();

// Client
public sealed class GraphicsSettings
{
    public int? Width, Height;              // null: WindowConfig's size
    public WindowMode Mode;                 // Windowed, Borderless, Exclusive (maps to FullscreenMode)
    public int? Monitor;                    // null: WindowConfig.Monitor
    public bool VSync = true;
    public int TargetFps;                   // 0: uncapped (the VSync fallback cap still applies)
    public int MsaaSamples = 4;             // 0/2/4/8; the default comes from WindowConfig
    public string Quality = "High";         // a QualityTier name
    public string? Backend;                 // a registered backend name; null: the game's default. Next launch.
}

public sealed class AudioSettings
{
    public Dictionary<string, float> Volume = new() { ["Master"] = 1, ["Music"] = 1, ["Sfx"] = 1, ["UI"] = 1 };
    public Dictionary<string, bool> Muted = new();
}
```

**Applying the settings.** `GraphicsSettingsPlugin` and `AudioSettingsPlugin` (client, opt-in) do three things:
- They read the saved value **before the window opens**, by building the effective `WindowConfig` with `WindowConfig.With(GraphicsSettings)`. A game that builds its own window config can call that helper itself.
- They apply changes live by watching `Settings<T>.Version`:
  - **Live:** size, mode, monitor, vsync, target FPS, quality, bus volumes and mutes.
  - **MSAA:** live where the device can recreate its multisample back buffer. Both devices render into their own back buffer since M20, so this is expected to work on both; otherwise it applies at the next launch.
  - **Next launch:** backend.
- They expose `GraphicsSettings.PendingRestart(applied)`, which lists the fields that need a restart, so a UI can say "applies after restart".

**Choosing the backend by name.** `Yeti.Client` can't reference `Yeti.Backend.Sdl3`, so the game registers what it ships: `ClientBackends.Register("sdl3", Sdl3Backend.Create)`. The raylib backend is registered as `"raylib"` by default.
- **Crash-loop guard:** before opening a window with a non-default backend, the plugin writes a `backend-pending` marker and deletes it after the first presented frame. If the marker is still there at the next launch, that backend failed (for example, no Vulkan driver), so the plugin falls back to the game's default backend, logs a warning and raises `GraphicsSettings.BackendFallback`. It reuses the session marker from §2.

**Quality tiers.** A tier is data, and the game owns the table.

```csharp
public sealed record QualityTier(string Name)
{
    public int ShadowResolution { get; init; } = 2048;  public int ShadowCascades { get; init; } = 4;
    public float ShadowDistance { get; init; } = 1;      // a multiplier on Lighting.Shadows.Distance
    public bool Ssao { get; init; } = true;   public bool Bloom { get; init; } = true;
    public float LodBias { get; init; } = 1;  public float ScatterDensity { get; init; } = 1;
    public float CullDistanceScale { get; init; } = 1;   public int ParticleLimit { get; init; } = 100_000;
    public long TextureBudgetBytes { get; init; } = 1L << 30;   // §3.6
    public Action<App>? Apply { get; init; }             // the game's own knobs
}
public sealed class QualityTiers { public IList<QualityTier> Tiers { get; } public QualityTier Current { get; } public void Set(string name); }
```

- **Defaults:** `Low`, `Medium`, `High` and `Ultra`, documented with their values. A game replaces the list or edits entries.
- **How it reaches the renderers:** renderers read the caps from one `RenderQuality` resource, which the tier writes. For example, SSAO runs only if both the camera's `PostProcess.Ssao` and `RenderQuality.Ssao` allow it. Component data in scenes is never rewritten.

### 1.3 Design: rebinding in `InputActions` (Core)

Bindings become public **values**. The fluent `Bind(...)` API stays unchanged.

```csharp
public enum InputDeviceKind : byte { Keyboard, Mouse, Gamepad }
public enum AxisDirection : sbyte { None = 0, Negative = -1, Positive = 1 }

/// One physical control: a key, a mouse button, a pad button, or one direction of a pad axis.
public readonly record struct InputControl(InputDeviceKind Device, int Code, AxisDirection Direction = AxisDirection.None);

public enum InputBindingKind : byte { Single, KeyAxis, KeyVector, Stick, Source }

/// A binding is 1..4 controls (KeyAxis: negative/positive; KeyVector: left/right/up/down) plus a pad slot.
public readonly record struct InputBinding(InputBindingKind Kind, InputControl A, InputControl B = default,
    InputControl C = default, InputControl D = default, int Pad = -1)
{ public int PartCount { get; } public InputControl this[int part] { get; } public bool IsRebindable { get; } } // Source: false

public sealed class InputAction
{
    public IReadOnlyList<InputBinding> Bindings { get; }      // a live view, no copy
    public IReadOnlyList<InputBinding> DefaultBindings { get; }
    public void SetBinding(int index, InputBinding binding);
    public void SetControl(int index, int part, InputControl control);
    public int AddBinding(InputBinding binding);
    public void RemoveBinding(int index);
    public void ResetBindings();                               // back to DefaultBindings
    public string? DisplayName { get; set; }                   // text or a localization key; null: Name
    public string ConflictGroup { get; set; } = "";            // actions conflict only within a group
    public bool Rebindable { get; set; } = true;
}
```

- **Defaults:** `InputActions.CaptureDefaults()` snapshots every action's bindings, and `InputBindingsPlugin` calls it automatically at the end of `Startup`. A game that defines actions later calls it again.
- **Saving only the changes:** `InputBindingOverrides` stores only the differences from the defaults, as `{ "version": 1, "actions": { "jump": [ { "index": 0, "controls": ["Keyboard:Space"] } ] } }`. Controls are written as `Device:Name` (enum names, so the files survive renumbering). When a game ships a new default, players keep their own changes and get the new default for actions they never touched. Unknown actions in a file are skipped with a warning, like unknown scene names.
- **Local multiplayer:** `InputBindingsPlugin(profile: "p2")` loads and saves `settings/input/p2.json`. A local-multiplayer game keeps one `InputActions` per player (Yeti already lets it bind actions to pad slots) and one profile each.
- **Listening for a new control:**

```csharp
public sealed class InputRebinder   // resource, Core
{
    public bool IsListening { get; }
    public void Begin(InputAction action, int bindingIndex, int part, in RebindOptions options = default);
    public void Cancel();
    public RebindResult? Result { get; }   // set for one frame when a control was captured or listening was cancelled
}
public record struct RebindOptions(InputDeviceKind Devices = Keyboard | Mouse | Gamepad,   // a flags variant
    Key CancelKey = Key.Escape, GamepadButton CancelButton = GamepadButton.MiddleRight,
    float AxisThreshold = 0.6f, IReadOnlyList<InputControl>? Excluded = null, int Pad = -1);
public readonly record struct RebindResult(bool Cancelled, InputControl Control, IReadOnlyList<InputConflict> Conflicts);
public readonly record struct InputConflict(InputAction Action, int BindingIndex, int Part);
```

  - **How it listens:** while listening, the rebinder sets `KeyboardCapturedByUI`/`GamepadCapturedByUI`, so gameplay and the UI's own actions see nothing. It takes the first new press, so keys held when listening started are ignored. An axis counts once it passes `AxisThreshold`, with its direction.
  - **The rebinder never resolves a conflict.** It reports conflicts, and the game decides: `InputActions.Swap(conflict, previous)`, `Clear(conflict)`, or reject. The default settings UI (§1.4) swaps, and a game can change that.
  - **Conflict detection:** `InputActions.FindConflicts(InputControl, string group)` searches only actions with the same `ConflictGroup`. The UI's `ui.*` actions get the group `"ui"`, so binding Enter to "interact" doesn't conflict with `ui.submit`.
- **Display names:** an `InputNames` resource (Core, with a client part that fills it in).
  - `InputNames.Get(InputControl)` returns an `InputGlyph(string Text, string IconKey)`. The text is localized through the string table when one has `input.key.space` style keys, and English otherwise. The icon key is stable (for example `pad.xbox.a`) and the game maps it to its own sprites.
  - **Keyboard layouts:** a new optional `IPlatform.KeyName(Key)`. On SDL3 it is `SDL_GetKeyName(SDL_GetKeyFromScancode(...))`, so the W key shows "Z" on AZERTY. On raylib it returns null, and the built-in table is used.
  - **Gamepad layouts:** `InputDevices.GetGamepadLayout(pad)` returns Xbox, PlayStation, Nintendo or Generic. SDL3 has `SDL_GetGamepadType`; raylib only has a name string, so it uses a name heuristic. A game can force a layout with `InputNames.LayoutOverride`.

### 1.4 Design: the optional default settings UI
The look belongs to the game (rule 10), so the UI is a **binder over named elements**. A default prefab is just one layout on top of it.
- **`SettingsMenuBinder`** (Yeti.Client, `Yeti.UI.Settings`, added by the opt-in `SettingsMenuPlugin`) attaches to any UI hierarchy and wires the elements it finds by `Name`:
  - `graphics.resolution`, `graphics.mode`, `graphics.vsync`, `graphics.msaa`, `graphics.quality`, `graphics.backend`
  - `audio.<bus>` sliders and `audio.<bus>.mute` toggles
  - a `bindings.list` container, which it fills with one row per rebindable action, cloned from a `bindings.row` template that has `label`, `binding0` and `binding1` children
  - `apply`, `revert` and `defaults` buttons

  Elements that are missing are skipped. A game can restyle the default prefab, replace it with its own prefab that uses the same names, or not use the binder at all.
- **Default prefab:** `yeti:ui/settings-menu` is plain panels and text with no art, so it is an obvious placeholder. Its strings are localization keys with English fallbacks.
- **New widget:** `UiChoice` (a value with left and right arrows, navigable by pad). Resolution, mode, MSAA, quality and backend need it. It is general purpose, so it goes in `Yeti.UI` next to `UiSlider`.
- **Rebinding flow:**
  1. Press a binding: the row shows `"Press a key…"` and calls `InputRebinder.Begin`.
  2. On a result with conflicts, the binder calls `SettingsMenuOptions.ResolveConflict`. The default swaps the two bindings and flashes the other row.
  3. Saves follow the Apply/Revert buttons, so nothing is saved while a slider moves.

### 1.5 Library options
None needed.

### 1.6 Recommendation
Build it as above, entirely on existing Yeti code. No decision is needed beyond the open questions Q1 and Q2.

### 1.7 Steps

| Step | Owner | Size | Depends on | Parallel with |
|---|---|---|---|---|
| **SR1** Public `InputControl`/`InputBinding`, the binding view and edit API, `CaptureDefaults`, `ConflictGroup`, `FindConflicts`, the `InputBindingOverrides` diff format and `InputBindingsPlugin` (profiles), `AddSettings<T>(key)`. Tests: diff round trip, a new default reaching a player, edges after a rebind | core-engineer | M | none | CR*, CT1, SR3 |
| **SR2** `InputRebinder` (capture, held-key suppression, axis threshold, cancel), `InputNames` core table and localization keys. Tests with `Yeti.Testing` | core-engineer | S | SR1 | SR3, SR4 |
| **SR3** `GraphicsSettings`/`AudioSettings`, the two plugins, `WindowConfig.With`, `ClientBackends` registry, crash-loop guard (uses the CR3 marker), live MSAA where possible, `QualityTiers` + `RenderQuality` consulted by shadows, SSAO, bloom, LOD, scatter, cull distances and particles | client-engineer | M | CR3 for the guard (or stub it) | SR1, SR2 |
| **SR4** `IPlatform.KeyName`, gamepad layout on both backends, client `InputNames` | client-engineer | S | SR2 | CT2 |
| **SR5** `UiChoice`, `SettingsMenuBinder`, `yeti:ui/settings-menu`, Platformer and Forest settings screens on it, guide "Settings and rebinding" | tools-engineer | M | SR2, SR3, SR4 | CT3, FB* |

### 1.8 Risks
- **Breaking changes:** making bindings public touches `InputAction`, a hot file. The private `Binding` struct stays the evaluation format, and the public `InputBinding` converts to and from it, so evaluation cost doesn't change (rule 7).
- **Resolution lists:** the platform must list modes per monitor. SDL3 has `SDL_GetFullscreenDisplayModes`; raylib exposes only the current mode, so on raylib the list falls back to common sizes that fit the monitor.
- **Live MSAA on the GL device** may not be reliable on every driver. If it isn't, MSAA applies at the next launch (the plugin reports which).

---

## 2. Crash reporting (no new library)

### 2.1 Design
`CrashReportPlugin` goes in **Yeti.Core** (`Yeti.Diagnostics`). It is headless and uses only the BCL and P/Invoke. It is a new built-in flag, `DefaultPlugins.CrashReports`, **on by default** (Q3). A game can turn it off, or replace parts through `CrashReportConfig`.

```csharp
public sealed record CrashReportConfig
{
    public string? Folder { get; init; }                 // null: <DataDirectory>/crashes
    public int KeepReports { get; init; } = 10;          // the oldest are deleted
    public int LogLines { get; init; } = 1000;           // ring size
    public bool PersistLogRing { get; init; } = true;    // memory-mapped mirror (native crashes, kills)
    public CrashDumpKind Dump { get; init; } = CrashDumpKind.Small;   // None, Small, WithHeap
    public bool WriteToStdErr { get; init; }             // null: true on HeadlessRunner
}
public sealed class CrashReports   // resource
{
    public IReadOnlyList<CrashReport> Pending { get; }   // found at startup, not yet handled by the game
    public void MarkHandled(CrashReport report);         // keeps the folder; Delete removes it
    public void Delete(CrashReport report);
    public void AddContext(string key, Func<string?> value);   // game breadcrumbs: level, build id, ...
    public event Action<CrashReport>? Crashing;           // in-process, best effort, keep it short
    public CrashReport? WriteReport(Exception exception, string reason);   // for handled-but-fatal errors
}
```

- **Capture:**
  - `AppDomain.CurrentDomain.UnhandledException` covers the main thread, any `Thread` and thread-pool work items. On .NET, an unhandled exception on any thread ends the process, and this event runs first.
  - `TaskScheduler.UnobservedTaskException` is logged as a warning and kept in the ring. It doesn't crash the process, and the engine doesn't change that.
  - **Which system failed:** `App` keeps the current phase and system index in two plain fields, written before each system runs (no allocation). The report names the system that threw. The frame profiler already has the names.
  - Exceptions the engine already contains stay contained: asset worker failures (`Failed` events) and scripts (`DisableOnException`).
- **Log ring:** `LogRingProvider : ILoggerProvider` is added with the console logger. It keeps the last `LogLines` formatted lines in a preallocated array of strings. Logging already allocates the message, so the ring adds no new per-frame allocation in the systems themselves.
  - **Native crashes:** with `PersistLogRing`, lines are also copied into a fixed-size memory-mapped file (`crashes/session.ring`). The OS keeps a mapped file's pages after the process dies, so the last lines survive native crashes, OOM kills and GPU driver resets.
- **Session marker:** `crashes/session.lock` is written at startup and deleted at a clean exit, including SIGTERM and Ctrl+C on `HeadlessRunner`. If the marker is still there at the next launch, the plugin turns the leftover ring into a report of kind `"abnormal-exit"` with no stack. That is the only signal for native crashes when no dump was configured. Power loss also leaves the marker, and the kind says so.
- **System info** (`report.json`):
  - Yeti, game (`YetiAppVersion`) and .NET versions, `RuntimeInformation.OSDescription`/`OSArchitecture`, process architecture
  - CPU name: Windows registry `ProcessorNameString`; Linux `/proc/cpuinfo`; macOS `sysctl machdep.cpu.brand_string`. Core count; memory from `GC.GetGCMemoryInfo()`
  - Uptime, frame count, `Time.FixedTick`, the active scenes
  - **Client extras** come from a `CrashContext` hook the client registers: backend, device name (`GL_RENDERER`/`GL_VERSION`; SDL 3.4's `SDL_GetGPUDeviceProperties` name and driver strings), window size, content scale, monitor. These are cached at startup, because a crash handler must not call into the GPU.
  - The game's `AddContext` values
  - **No** user name, machine name or command-line values. Paths under the user's home folder are shortened to `~`.
- **Dumps:**
  - **Windows:** `MiniDumpWriteDump` from `dbghelp.dll`, which is in System32 on every Windows. It is P/Invoked under a lock (dbghelp is single-threaded), with `Marshal.GetExceptionPointers()` when it isn't zero.
    - `Small` = `MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules | MiniDumpWithIndirectlyReferencedMemory`, a few MB.
    - `WithHeap` adds `MiniDumpWithPrivateReadWriteMemory` (hundreds of MB, but readable with SOS).
  - **Linux:** spawn the runtime's own `createdump` (in `RuntimeEnvironment.GetRuntimeDirectory()`, which self-contained publishes include) with `createdump -f <folder>/core.<pid> --triage|--withheap <pid>`, and wait for it with a 30 s timeout. The child needs ptrace permission on its parent, so the plugin first calls `prctl(PR_SET_PTRACER, childPid)` through libc, as the runtime does. If this fails, there is no dump, and the report says why.
  - **macOS:** no dump in M21 (`None`). The report and the log are still written.
  - **Native crashes** don't reach managed handlers. They are covered by the session marker above plus, where the launcher can set environment variables before the runtime starts, the runtime's own `DOTNET_DbgEnableMiniDump=1`, `DOTNET_DbgMiniDumpType`, `DOTNET_DbgMiniDumpName=<folder>/core.%e.%p.%t` and, on Linux, `DOTNET_EnableCrashReport=1`. These are read only at startup.
- **Crash folder:** `<DataDirectory>/crashes/<yyyyMMdd-HHmmss>-<pid>/` holds `report.json`, `log.txt` and `dump.dmp` or `core.<pid>`. It is written **directly with `File`**, never through `ISaveStorage`: a dying process must not go through a cloud storage backend.
- **Upload is the game's.** The engine has no network code here. At the next startup, `CrashReports.Pending` lists reports the game hasn't handled. The game asks the player for consent if it wants to, uploads with its own client (Sentry, Backtrace, its own endpoint), then calls `MarkHandled` or `Delete`. Nothing is sent by default.
- **Headless servers:**
  - Same plugin. `WriteToStdErr` (on for `HeadlessRunner`) also prints a one-line JSON summary plus the stack to stderr, which container logs keep.
  - The process exits non-zero, so an orchestrator restarts it.
  - `Yeti.Build`'s generated Dockerfile gets `ENV DOTNET_DbgEnableMiniDump=1 DOTNET_DbgMiniDumpType=1 DOTNET_DbgMiniDumpName=/data/crashes/core.%e.%p.%t DOTNET_EnableCrashReport=1`, behind a new property `YetiServerCrashDumps` (default `true`). The crash folder is documented as a volume.
- **Defaults to list in the hand-off:** on by default, `<DataDirectory>/crashes`, keep 10 reports, 1000 lines, Small dumps on Windows and Linux, none on macOS, stderr on headless servers.

### 2.2 Library options
None. The BCL, plus dbghelp (part of Windows) and `createdump` (part of the .NET runtime that already ships).

### 2.3 Steps

| Step | Owner | Size | Depends on | Parallel with |
|---|---|---|---|---|
| **CR1** `CrashReportPlugin`, `DefaultPlugins.CrashReports`, handlers, current-system tracking in `App`, `LogRingProvider`, system info, report writer and retention, `Pending`/`MarkHandled`/`Delete`, `AddContext`, `Crashing`. Tests: a throwing system in `Yeti.Testing` writes a report naming it; retention; no allocation per frame | core-engineer | M | none | SR*, CT*, FB* |
| **CR2** Windows `MiniDumpWriteDump`, Linux `createdump` + `prctl`; `CrashDumpKind`. Tests: a child-process test that crashes on purpose and checks the files (Windows and Linux CI) | core-engineer | S | CR1 | SR1 |
| **CR3** Session marker + memory-mapped ring, `abnormal-exit` reports, client `CrashContext` (device info cached at startup), stderr summary, Dockerfile `ENV` (`YetiServerCrashDumps`), guide section | core-engineer (Dockerfile: netcode-engineer's `deploy/` + `Yeti.Build`, small edit called out) | S | CR1 | SR1 |

### 2.4 Risks
- **Self-dumping:** Microsoft advises dumping from another process. For managed exceptions the process is still healthy, so in-process `MiniDumpWriteDump` works. For native crashes we rely on the marker or the environment variables.
- **`createdump` under Docker or a hardened kernel** can be refused by ptrace rules (Yama scope 2 or 3, seccomp). The report still gets written, with "dump unavailable: <reason>".
- **Disk use:** `WithHeap` dumps are large, so the default is `Small`, and retention caps the count.
- **Privacy:** the report never includes environment variables or the command line. `AddContext` is the game's responsibility, and the guide says so.

---

## 3. Compressed textures and streaming

### 3.1 What exists today
- `TextureFormat` (internal, `Yeti.Backend`) has only uncompressed formats: `Rgba8`, `Rgba16F`, `Rgba32F`, `R32F`, `R8`, `Depth24` and `Depth32F`.
- `IGpuDevice.CreateTexture(TextureDesc{..., MipLevels})`, `UploadTexture`/`UpdateTexture(TextureRegion(X, Y, W, H, MipLevel))` and `GenerateMipmaps` exist. The GL device loads its own GL functions (`GlApi`). The SDL3 device goes through `ISdlGpu`.
- Textures are PNG and similar files, decoded on a worker (raylib's stb on both backends) and uploaded as RGBA8 **UNORM**. Yeti does no sRGB decoding, and its shaders work in gamma space, as raylib does.
- `Yeti.Build` is MSBuild-only (no assembly). It packs assets into `assets.yetipak` (zip).

### 3.2 Formats and device support

| Use | Format | GL 3.3 core | SDL3 GPU (Vulkan, Metal) |
|---|---|---|---|
| Colour, alpha | **BC7** (`RGBA_BPTC_UNORM`) | **Not core:** `ARB_texture_compression_bptc` (core only from GL 4.2). Every DX11-class desktop driver exposes it, so check for the extension and fall back | `SDL_GPU_TEXTUREFORMAT_BC7_RGBA_UNORM`; check with `SDL_GPUTextureSupportsFormat` (Vulkan `textureCompressionBC`; Metal on Apple silicon Macs) |
| Normal maps (RG) | **BC5** (`RG_RGTC2`) | **Core since 3.0** (RGTC) | `BC5_RG_UNORM` |
| Masks, height, roughness (R) | **BC4** (`RED_RGTC1`) | **Core since 3.0** | `BC4_R_UNORM` |
| Opaque, low budget (optional tier) | BC1 | `EXT_texture_compression_s3tc` (an extension, never core) | `BC1_RGBA_UNORM` |
| HDR (later, PBR in M22) | BC6H | `ARB_texture_compression_bptc` | `BC6H_RGB_FLOAT` |

- **sRGB:** the formats stay **UNORM** so they match today's gamma-space shading and the goldens. The importer records an `srgb` flag in the KTX2 file for the M22 PBR work, which can switch to the `_SRGB` formats.
- **CPU fallback:** when the device lacks a format, the loader decodes the KTX2 levels to RGBA8 on the worker. The decoder is a C# port of **bcdec** (MIT or Unlicense, iOrange/bcdec, one header, BC1–BC7). It is small, has no dependency, and ships in `Yeti.Client`.
- **Device contract changes (internal):**
  - `TextureFormat.Bc1`, `Bc4`, `Bc5`, `Bc7`
  - `TextureFormats.IsBlockCompressed`/`BlockBytes`
  - `IGpuDevice.SupportsFormat(TextureFormat)`
  - **Uploads:** compressed uploads take whole 4×4 blocks (region X, Y, W and H must be multiples of 4, or reach the mip's edge). Rows are block rows.
  - **Not allowed on compressed textures:** `GenerateMipmaps` (mips come from the file), `Readback`, and use as a render target.
  - `RecordingDevice.Validate` enforces each rule. GL uses `glCompressedTexImage2D`/`glCompressedTexSubImage2D`, added to `GlApi`.

### 3.3 Where encoding happens: at import, with a cache
Encoding is slow (a 2048² BC7 texture takes seconds), so it has to be cached. Doing it only at publish time would make the first publish slow and would mean the dev build never shows what ships. So encoding happens in **one import pipeline**, used by three callers:

- **The import pipeline** goes in a new build-time package, `Yeti.Import`. Games reference it with `PrivateAssets="all"`, and it never reaches a published game. `Yeti.Import.Fbx` (§4) shares it.
  - **Processors** turn a source asset into a product: `.png/.jpg/.tga` → `.ktx2`, and `.fbx` → `.glb`.
  - **Cache:** `<project>/.yeti/import-cache/<sha256 of source bytes + settings + processor version>.<ext>`, shared by every caller. Git ignores it.
  - **Settings per asset:** a sidecar `<file>.import.json` (`{ "compression": "bc7|bc5|bc4|bc1|none", "mips": true, "srgb": false }`) or MSBuild item metadata (`<YetiTexture Include="assets/ui/**" Compression="none" />`). Sidecars are diff-friendly and travel with renames (the M12 rename code learns to move them).
- **Callers:**
  1. **`Yeti.Build` publish:** a `YetiImportAssets` target runs the `yeti-import` tool (a framework-dependent console app shipped in the `Yeti.Build` package's `tools/` folder, run with `dotnet exec`) over the publish output's `assets/` folder, before packing. The products replace their sources in the output, with the redirect manifest below.
  2. **The editor and Debug runs (opt-in):** `AssetConfig.UseImportProducts = true` makes Debug runs load cached products, encoding missing ones on a worker. The default is false: dev runs load PNGs as they do today, so iteration stays fast and the goldens don't change.
  3. **The editor's Assets panel** gets a "Reimport" action.
- **Redirects:** the asset key stays the source path. Scenes keep `"textures/rock.png"`, and the published `assets/.yeti/imports.json` maps `textures/rock.png` → `textures/rock.png.ktx2`. `AssetServer` consults the map before a loader is chosen (a small Core change). Hot reload and renames keep working on the source key.
  - **Manifest format (CT2, implemented in `Yeti.Core`'s `ImportRedirects`):** `assets/.yeti/imports.json` is `{ "version": 1, "redirects": { "textures/rock.png": "textures/rock.png.ktx2" } }`, both paths relative to the asset root with forward slashes. Products are named `<source>.ktx2` (the texture loader finds the source's filter setting by stripping `.ktx2`). An entry that leaves the root, a wrong version or bad JSON is logged and ignored. The manifest is read once, on the first load; no manifest means no redirects.
- **Container:** KTX2 (Khronos), without supercompression. Mip levels are stored smallest first, which streaming needs (§3.6). The KTX2 reader and writer are about 300 lines of C# in `Yeti.Client` (reader) and `Yeti.Import` (writer). Asset packs already deflate them.
- **KTX2 product spec (the contract between CT3's writer and CT2's reader; client-engineer, M21 CT2).** `yeti-import` writes, and `Ktx2Reader` in `Yeti.Client` accepts, exactly this:
  - The KTX 2.0 identifier, then the 80-byte header and the level index, all little-endian, as the Khronos KTX 2.0 spec lays them out.
  - `vkFormat`, one of: `VK_FORMAT_BC7_UNORM_BLOCK` (145) or `_SRGB_BLOCK` (146); `VK_FORMAT_BC5_UNORM_BLOCK` (141); `VK_FORMAT_BC4_UNORM_BLOCK` (139); `VK_FORMAT_BC1_RGBA_UNORM_BLOCK` (133) or `_SRGB_BLOCK` (134); `VK_FORMAT_R8G8B8A8_UNORM` (37) or `_SRGB` (43). **The `srgb` sidecar flag is written as the `_SRGB` variant.** The reader maps both variants to the same UNORM device format (shading stays in gamma space) and reports `Srgb` for M22.
  - `typeSize` 1; `pixelDepth` 0; `layerCount` 0; `faceCount` 1; `supercompressionScheme` 0 (none: packs deflate the file). 2D textures only.
  - `levelCount` ≥ 1 (0, "generate at load", is read as 1). Level *i* is `max(1, width >> i)` × `max(1, height >> i)`, and its `byteLength` and `uncompressedByteLength` are exactly its 4×4 blocks (BC) or `w*h*4` bytes (RGBA8). A full chain ends at 1×1; a partial chain is allowed.
  - Level data in the file **smallest mip first** (the KTX2 rule), each level's offset aligned to 16 bytes (lcm of the block size and 4). Block rows are top-down, the same row order as the PNG the product came from, so UVs don't change.
  - A Data Format Descriptor is written (the spec requires one) but the reader only bounds-checks it. Key/value data is optional; the reader ignores it. `KTXwriter` = `yeti-import <version>` is recommended.
  - Width and height are 1..16384, and at most `1 + floor(log2(max(w, h)))` levels. The reader rejects any other file with `InvalidDataException` (bounded like the M20 importer hardening: every offset and length is checked against the file before it is read).
- **What gets compressed by default:** `YetiTextureCompression` = `none|bc`. The **2D template sets `none`**, because block compression smears pixel art, and the **3D template sets `bc`**.
  - **Choosing the format:** BC7 by default; BC5 when the texture is a glTF/FBX normal map (the model processor marks them); otherwise whatever the sidecar or the item metadata says.
  - **Small textures:** anything smaller than 64 px on a side stays uncompressed. The limit is a property, `YetiTextureMinSize`.

### 3.4 Library options

| Option | Package and version (published) | Licence | Natives (win-x64 / linux-x64 / osx) | Health | Verdict |
|---|---|---|---|---|---|
| **BCnEncoder.NET** | **`BCnEncoder.Net` 2.3.0** (2026-03-05); dependency on net10 (netstandard2.1 group): `CommunityToolkit.HighPerformance` 8.4.0 (MIT) | MIT OR Unlicense | **Managed** (0.26 MB), so it runs anywhere, macOS included | 162 stars, pushed 2026-12-15, releases 2025-05 and 2026-03 | **Recommended.** Build time only. BC1–BC7 and BC6H encode and decode, KTX/DDS. Its BC7 quality is a bit below bc7e/Compressonator, which the cache and a "Best" quality setting make acceptable |
| Compressonator (AMD) | `YellowDogMan.Compressonator.NET` 1.1.2 (2025-12-15); Compressonator V4.6.0 (2026-10-20) | MIT | `CMP_Compressonator` + `CMP_Framework`: 2.33 MB win-x64 / 3.88 MB linux-x64 / **no osx** | Wrapper: 3 stars, by Yellow Dog Man (Resonite); Compressonator: 1.5k stars, active | Fallback if BC7 quality matters more than portability. No macOS editor support |
| bc7enc_rdo | `YellowDogMan.bc7enc.NET` 0.3.0 (**2026-12-16, only 3 days old**) | MIT AND Apache-2.0 (bc7e.ispc) | 1.73 MB / 3.03 MB / **no osx** | Wrapper: 0 stars, a single release; upstream richgel999/bc7enc_rdo pushed 2026-07 | **No:** fails the 2-week rule and has no macOS. Building the natives ourselves (C++ and ISPC) is too much infrastructure for this |
| Basis Universal | `BasisUniversal.NET` 1.0.0 + `BasisUniversal.Native` 1.0.0 (2026-06-02); upstream v2_50 (2026-08-03) | Apache-2.0 (+ BSD-3 in the natives) | `basisu`: 3.31 MB / 4.60 MB / 7.78 MB (universal) | Wrapper: 0 stars, single maintainer, one release; upstream BinomialLLC 3.2k stars, active | **Not for M21.** Basis is a *universal* format: the transcoder would have to ship in every game. That pays off for mobile and web, which aren't targets. Revisit if they become targets |

### 3.5 Recommendation
`BCnEncoder.Net` 2.3.0 (+ `CommunityToolkit.HighPerformance` 8.4.0) in `Yeti.Import`, at build and import time only. The bcdec C# port is the runtime fallback, and the KTX2 reader and writer are our own.

### 3.6 Streaming: mip residency by distance and budget
This sits on the M19 device contracts, without virtual or sparse textures.

- **Opting in:** `TextureStreaming` (client resource) applies to textures loaded from KTX2 with mips, unless the asset key has `?stream=false`. 2D sprites, UI and render targets never stream.
- **Residency by re-creating:** a streamed texture starts with only its smallest mips that fit in `StartResidentBytes` (default 64 KB), read first because KTX2 stores the small mips first.
  - **Promoting** creates a larger `GpuTexture`, uploads the new top levels read from the file, copies the resident lower levels across on the GPU with `CopyTexture` (extended with a mip level), and swaps the handle under the same asset id, like hot reload.
  - **Demoting** does the reverse.
  - This uses only `CreateTexture`, `UploadTexture`, `CopyTexture` and deferred `Destroy`, so it works the same on GL and SDL3. It needs no min-LOD sampler clamp, and memory accounting is exact.
- **Priority:** in `Render`, each renderer that binds a streamed texture reports the mip it wants: `log2(textureSize / projectedSizePx)`, where `projectedSizePx` is the projected diameter of the object's bounding sphere, scaled by a per-material `TexelDensity`, default 1. The scale can be set in the material or the import sidecar. That gives one `min` per texture per frame, stored in a preallocated array indexed by texture id (no allocation).
- **Budget:** `TextureStreaming.BudgetBytes` (default from the quality tier: 1 GB High, 512 MB Medium, 256 MB Low).
  - Each frame, in `First`, the manager sorts the requests by want minus resident (stable, no allocation) and promotes as far as the budget allows. It is limited by `MaxUploadBytesPerFrame` (default 8 MB) through the existing per-frame asset budget.
  - Over budget, it demotes the textures whose wanted mip is furthest below what is resident.
  - Hysteresis of one mip and a 1 s cooldown stop thrashing.
- **Reading:** worker threads read the KTX2 level byte ranges through `IFileProvider`. The zip provider reads entries as streams, so a stored (uncompressed) `.ktx2` entry can be read in ranges; packs store KTX2 uncompressed through the existing `YetiZipStoredExtensions`.
- **Editor:** the Stats panel shows resident bytes, the budget, and the textures waiting for promotion. A debug view tints each texture by its resident mip.

### 3.7 Steps

| Step | Owner | Size | Depends on | Parallel with |
|---|---|---|---|---|
| **CT1** Device BC formats: `TextureFormat` additions, `SupportsFormat`, GL compressed upload with extension checks, SDL3 formats and support checks, `RecordingDevice` rules, the bcdec C# port as the CPU fallback. Tests: recording rules, a round trip through readback-free checks, bcdec against reference blocks | client-engineer | M | **after the SDL3 perf work merges** (same files) | CR*, SR1/SR2 |
| **CT2** KTX2 reader + texture loader (mips from the file, CPU fallback), `AssetServer` redirect manifest (`.yeti/imports.json`, Core, small) | client-engineer (+ core edit) | S | CT1 | SR4 |
| **CT3** `Yeti.Import` package: processor API, content-hash cache, sidecars, texture processor on BCnEncoder.Net, KTX2 writer, `yeti-import` tool; `Yeti.Build` `YetiImportAssets`, `YetiTextureCompression`, `YetiTextureMinSize`, item metadata; template defaults; `AssetConfig.UseImportProducts`; rename support for sidecars. Tests: cache keys, publish e2e with `bc` | tools-engineer | M–L | approval; CT2 for the end-to-end test | FB1, SR5 |
| **CT4** Texture streaming: residency manager, priority reports from `Renderer3D` (mesh, model, terrain, scatter), budget and hysteresis, `CopyTexture` mip support, quality-tier budget, Stats panel and debug view. Tests on `RecordingDevice`; Forest bench with streaming on | client-engineer | L | CT2, SR3 (tier budget, or a constant) | FB2, MO1 |

### 3.8 Risks
- **Goldens:** compressed textures change pixels. Dev runs stay uncompressed by default, so the goldens don't change. A new golden scene with `UseImportProducts` covers BC on both backends, compared within the M20 tolerance.
- **Import time on large projects:** the content-hash cache can be shared (CI cache, a team drive). Changing the encoder version invalidates everything, which is intended.
- **Missing BPTC on some GL 3.3 drivers** (old Intel on Linux Mesa may lack it): the CPU fallback works but uses 4× the memory. The loader logs this once.
- **Streaming pop-in:** mitigated by hysteresis and by starting at a mip that isn't tiny. Games tune `StartResidentBytes` and `TexelDensity`.

---

## 4. FBX import

### 4.1 Design: convert FBX to GLB at import time
The glTF importers (raylib's cgltf path and the SDL3 SharpGLTF port, bit-identical per D-074 I1) already define what a model is: `MeshData` per primitive, `JOINTS_0`/`WEIGHTS_0` skinning, `BoneData` and the bind pose, material maps, and animation clips. The surest way to give FBX **the same output** is to make FBX produce a glTF that both importers load:

- **`Yeti.Import.Fbx`** (build-time package, §3.3) registers a processor `.fbx` → `.glb`:
  1. ufbx loads the file with `target_axes = right-handed Y-up`, `target_unit_meters = 1`, `space_conversion = MODIFY_GEOMETRY` and `pivot_handling = ADJUST_TO_PIVOT`, so pivots and geometry transforms are baked the way glTF expects.
  2. **Meshes:** triangulated per material part; positions, normals, UV0/UV1, colours, tangents if present.
  3. **Skinning:** the 4 strongest weights per vertex, renormalized (the limit Yeti's GPU skinning has); the bind pose from the skin clusters.
  4. **Animations:** each FBX anim stack becomes a glTF animation, baked with `ufbx_bake_anim` at the source's frame rate (default 30, set in the sidecar), with linear samplers. Constant channels are dropped.
  5. **Materials:** FBX Lambert/Phong or `ufbx_material.pbr` → glTF metallic-roughness: base colour factor and texture, normal map (marked for BC5), emissive, and an alpha mode from transparency. The texture paths are kept relative and copied next to the `.glb`.
  6. The C# side writes the `.glb` with `SharpGLTF.Core` (approved in D-074; `ModelRoot.SaveGLB`).
- **At runtime** `Models.Load("hero.fbx")` follows the redirect to `hero.fbx.glb`, so nothing new runs in a published game. In Debug with `UseImportProducts`, or with an editor, the processor converts on first load and caches the result.
- **FBX at runtime (opt-in, for mod support):** a game that wants to load FBX files at runtime references `Yeti.Import.Fbx` normally. It then registers the processor as a runtime loader, and the native library ships with that game.
- **Native shim:** rather than mirroring ufbx's large structs (unions, lists, about 6,000 lines of header) in C#, a small `yeti_fbx.c` (about 400 lines, our own, MIT) calls ufbx and fills flat arrays. The P/Invoke surface is about 12 functions, such as `yeti_fbx_open`, `yeti_fbx_mesh_count`, `yeti_fbx_mesh_vertices`, `yeti_fbx_bake_clip` and `yeti_fbx_error`, all with blittable structs, so it stays easy to audit.
- **Building the native library:** a CI workflow (`build-natives.yml`, manual or on a change under `native/ufbx/`) compiles `ufbx.c` + `yeti_fbx.c`. The library is about 1 MB per RID (estimated; ufbx.c is 1.2 MB of source). It is built:
  - with clang-cl on Windows for win-x64
  - with gcc on Ubuntu 22.04 for linux-x64 (an old glibc, for compatibility)
  - with clang on macOS for osx-arm64 and osx-x64 (or one universal library)

  The binaries are committed under `src/Yeti.Import.Fbx/runtimes/` with a `NATIVE-VERSIONS.md` that records the ufbx tag, the compiler and a SHA-256. The workflow re-verifies them, so the repository never trusts an unbuilt binary. `ufbx.c` is vendored at a pinned tag with its licence.
- **Proof:** the test asset set gets the robot (and one more rig) **exported both as FBX and as glTF from the same source in Blender**. A test imports both through the same glTF importer and compares the mesh counts, vertex positions, skin weights, bone hierarchy and bind pose, and the sampled clip poses, within an epsilon. A golden scene shows the FBX robot animating.

### 4.2 Library options

| Option | Version (date) | Licence | Natives | Health | Verdict |
|---|---|---|---|---|---|
| **ufbx** (C, our shim, our CI build) | **v0.23.2** (2026-12-04; v0.24.0 and v0.25.0 are under 2 weeks old today) | **MIT or Unlicense** (dual, your choice) | Built by us: win-x64, linux-x64, osx-arm64/x64, about 1 MB each (estimate) | 1.5k stars, pushed 2026-12-18, frequent tags; widely used (in Godot's FBX importer) | **Recommended.** Very good FBX coverage (pivots, geometry transforms, animation baking, many exporter quirks), a single C file, no dependency |
| Ufbx.NET (pure C# port of ufbx) | `ufbx.net` 0.23.0-alpha.0.4 (2026-10-05) | Same terms as ufbx (LICENSE file) | Managed (0.51 MB), no natives | **2 stars, alpha, one maintainer**; a 47k-line port of ufbx 0.23.1 | **No for now:** too young to depend on. Worth watching: it would remove the native build |
| Assimp via AssimpNetter | `AssimpNetter` 6.0.6 (2026-11-23) | Wrapper MIT; Assimp BSD-3 | `assimp`: 5.95 MB win-x64 / **15.31 MB** linux-x64 / 10.17 MB osx-x64 (26 MB nupkg) | Wrapper 77 stars, releases 2026-03/06/11; Assimp 13k stars, v6.0.6 (2026-11) | Fallback. Assimp's FBX path is weaker than ufbx's on pivots, animation and skinning, and its native library is 6–15× larger |
| Assimp via Silk.NET | `Silk.NET.Assimp` 2.23.0 (2026-01-23) + `Ultz.Native.Assimp` 6.0.2 + `Silk.NET.Core` + `Silk.NET.Maths` | MIT; Assimp BSD-3 | 5.77 MB win-x64 / 11.56 MB linux-x64, shipped twice (`.so.5` and `.so.6`); 41 MB nupkg | Silk.NET 2.x is in maintenance while 3.0 is developed | **No:** heavier, with more dependencies than AssimpNetter |
| Original AssimpNet | `AssimpNet` 5.0.0-beta1 (2020) | MIT | n/a | Abandoned | **No** |

### 4.3 Recommendation
ufbx v0.23.2 (or the newest tag at least two weeks old when FB1 starts), vendored and built by our CI behind `yeti_fbx.c`, converting to GLB at import. Assimp is the fallback if the maintainer rejects building natives (Q5).

### 4.4 Steps

| Step | Owner | Size | Depends on | Parallel with |
|---|---|---|---|---|
| **FB1** Vendor ufbx, write `yeti_fbx.c`, `build-natives.yml` (win-x64, linux-x64, osx), commit the natives with `NATIVE-VERSIONS.md`, P/Invoke layer in `Yeti.Import.Fbx`, a native-loading test on all CI OSes | qa-engineer (CI) + tools-engineer (shim) | M | approval; the `Yeti.Import` skeleton from CT3 | CT1, CT4, SR* |
| **FB2** FBX → GLB processor (axes, units, pivots, skinning, baked clips, materials), sidecar options (frame rate, scale), the redirect, Debug or editor conversion, dual-export test assets and the equivalence test, a golden scene, guide section | tools-engineer (+ client-engineer review of importer parity) | M | FB1, CT3 | CT4, MO1 |

### 4.5 Risks
- **Maintaining a native build:** mitigated by one C file, a pinned tag and CI that re-verifies the hashes.
- **FBX features glTF can't express:** blend shapes are dropped for now, because Yeti has no morph targets. Each one is logged once per file. Cameras and lights are ignored, and custom properties become glTF `extras`.
- **Exporters differ:** the equivalence test uses Blender exports. Maya and Max quirks are mostly handled inside ufbx, and the guide lists the tested exporters.

---

## 5. Steamworks: `Yeti.Steam`

### 5.1 Design
- **The package:** `Yeti.Steam` depends only on `Yeti.Core`, so shared gameplay and servers may reference it (rule 1).
  - It is never added by default. `app.AddPlugin(new SteamPlugin(new SteamConfig { AppId = 480 }))` is opt-in, and AppId 480 is Valve's test app (Spacewar).
- **Platform-neutral services in Core:** small interfaces, so gameplay never references a store:

```csharp
// Yeti.Core, Yeti.Platform: tiny, with no-op defaults inserted by the built-in Persistence plugin.
public interface IAchievements { bool IsAvailable { get; } void Unlock(string id); bool IsUnlocked(string id);
                                 void SetProgress(string id, int current, int max); void Clear(string id); }
public interface IRichPresence  { void Set(string key, string? value); void Clear(); }
```

  - **Defaults:** the no-op implementations log at Debug. A game can insert its own, for example a local achievements file.
  - **Steam implementations:** `SteamPlugin` inserts `SteamAchievements` and `SteamRichPresence`, replacing the defaults.
- **`Steam` resource:**
  - `IsAvailable`, `AppId`, `UserId` (a `ulong` wrapped in `SteamId`), `PersonaName` and `Language`.
  - `Overlay` with `IsActive`, an `Activated` event and `Open(SteamOverlayPage)`, plus `OpenStore(appId)` and `OpenUrl(url)`.
  - `Stats` (int and float stats, `Store()`), batched: `StoreStats` runs at most every `StoreInterval` (default 10 s) or at `Flush()`, and at shutdown.
- **Startup** (in `Build`, before the window):
  - `SteamAPI_RestartAppIfNecessary(appId)` when `SteamConfig.RestartIfNotLaunchedBySteam` (default **true** in Release and false in Debug). If it returns true, the app exits cleanly.
  - Then `SteamAPI_InitFlat`.
  - **If initialization fails** (Steam isn't running, there is no library, or the app id is wrong), the plugin logs a warning and sets `Steam.IsAvailable = false`, and every service stays a no-op. `SteamConfig.Required = true` makes it a fatal error with a readable message instead.
- **Callbacks:** manual dispatch (`SteamAPI_ManualDispatch_Init`/`RunFrame`/`GetNextCallback`/`FreeLastCallback`/`GetAPICallResult`) is pumped once per frame in `First` at `SystemOrder.Engine`. The callbacks are copied into preallocated structs and raised as Yeti events: `UserStatsReceived`, `GameOverlayActivated`, `RemoteStorage` results, `GameRichPresenceJoinRequested`.
- **The overlay** draws itself by hooking the swapchain (OpenGL on raylib; Steam's Vulkan layer on SDL3). Yeti only reports `Overlay.Activated`. Whether to pause is up to the game, and the sample pauses.
- **Headless-safe:** the native library is loaded lazily with `NativeLibrary.TryLoad` inside `SteamPlugin.Build`. An app that doesn't add the plugin never loads it, so a server referencing `Yeti.Steam` only for `IAchievements` types stays clean. `tools/check-headless.ps1` is extended so `steam_api` is allowed only when the server project opts in. Dedicated Steam game servers (`SteamGameServer_Init`) and a Steam networking `INetTransport` are **later** work, not M21.
- **The binding is our own.** `Yeti.Steam` P/Invokes about 45 functions of Valve's **flat C API** (`steam_api_flat.h`):
  - init and shutdown
  - manual dispatch
  - `ISteamUserStats` (achievements, stats)
  - `ISteamFriends` (rich presence, overlay)
  - `ISteamRemoteStorage` (file read, write, delete, list)
  - `ISteamUtils` (overlay state)
  - `ISteamUser` (SteamID)

  Callback structs get explicit layouts with the right pack per OS: 8 on Windows, 4 on Linux and macOS, which is the split that makes Steamworks.NET ship separate assemblies per platform. The surface sits behind an `ISteamApi` seam with a fake for the tests, as `ISdlGpu` does for SDL3.

### 5.2 Binding options

| Option | Version (date) | Licence | What it ships | Health | Verdict |
|---|---|---|---|---|---|
| **Own flat-API P/Invoke** | n/a | Ours | Nothing third-party except Valve's library, which the game supplies | We maintain about 45 signatures and about 6 callback structs | **Recommended.** No managed dependency. No per-RID assemblies. We pin the SDK version we test (1.65, the latest Valve SDK, which Steamworks.NET 2025.165.0 also binds) |
| Steamworks.NET (NuGet) | `Steamworks.NET` **2024.8.0** (2024-08-29; Steamworks SDK 1.60). The newer **2025.165.0** (SDK 1.65, 2026-10-29) is **only on GitHub** as a Unity package or standalone zip | MIT | Managed only, with a **separate assembly per RID** (`runtimes/<rid>/lib/...`, 0.39 MB each) and no Valve libraries | 3.7k stars, pushed 2026-10, regular SDK updates | Fallback. Complete and proven, but the NuGet package is two SDK versions behind, and the per-RID assemblies complicate plain `dotnet build`/`run` without a RID |
| Facepunch.Steamworks | NuGet `Facepunch.Steamworks` **2.3.3 (2020)**, Win64 only; GitHub release **2.5.2** (2026-04-23) as a zip | MIT | `Facepunch.Steamworks.Win64/Win32/Posix.dll` variants, **bundles Valve's `steam_api*.dll`** in the zip and NuGet | 3.8k stars, pushed 2026-12 | **No:** the NuGet package is stale, there are separate Posix and Win assemblies, and it redistributes Valve binaries itself |
| Steamworks.NET.AnyCPU (fork) | `Steamworks.NET.AnyCPU` 2026.165.3 (2026-10-22) | MIT | One `net10.0` assembly + **Valve's natives on NuGet** (win-x64 0.32 MB, linux-x64 0.39 MB, osx 0.43 MB) | 8 stars, one maintainer | **No:** a third party redistributing Valve's binaries through NuGet is exactly what §5.4 avoids |

### 5.3 Cloud saves through `ISaveStorage`
- **Zero code: Steam Auto-Cloud.** It is configured on the Steamworks partner site and syncs `<DataDirectory>/saves` and `settings/input` by path pattern. The guide documents this first, because it needs no Yeti code.
- **`SteamCloudStorage : ISaveStorage`** is for games that want API control. It wraps an inner storage (`FileSaveStorage` by default), and does this:
  - **Writes:** to the local file first, then `FileWrite` to Steam Cloud for the keys that `CloudKeyFilter` accepts. The default accepts `saves/**`, `settings/input/**` and `settings/audio.json`, and **not** `settings/graphics.json`, which is per machine.
  - **Reads:** prefer the local copy; at startup, after the cloud sync, a newer cloud copy replaces it (`GetFileTimestamp`).
  - **Deletes:** both copies; `List` merges them.

  A game enables it with `AppConfig.SaveStorage = new SteamCloudStorage(...)`. Because `AppConfig` is built before plugins, `SteamCloudStorage` defers cloud calls until `Steam.IsAvailable`, and until then behaves as its inner storage.
- **Limits:** Steam Cloud has a per-app quota. `Write` throws an `IOException` (as the interface documents) when it is exceeded, after the local write has succeeded.

### 5.4 What ships, and the rule-8 exception
Valve's Steamworks redistributable is proprietary: the Steamworks SDK Access Agreement allows redistributing `redistributable_bin` with a Steam game, but it isn't open source.

**The exception to request:**
- `Yeti.Steam` may load, at run time, Valve's Steamworks redistributable library:
  - `steam_api64.dll` (win-x64, about 0.32 MB)
  - `libsteam_api.so` (linux-x64, about 0.39 MB)
  - `libsteam_api.dylib` (macOS, about 0.43 MB)
- `Yeti.Build` may copy those files from a folder the game developer supplies (`YetiSteamSdk`, pointing at their downloaded Steamworks SDK's `redistributable_bin`) into that game's publish output.
- **The files are never committed to the Yeti repo, never put in any Yeti NuGet package, and never stored as CI artifacts.**
- The game developer accepts Valve's agreement when downloading the SDK.
- CI tests `Yeti.Steam` against the fake `ISteamApi`. A manual test with the real library runs on the dev machine with `YETI_STEAM_SDK` set.

**What a published Steam game contains because of this:**
1. **`Yeti.Steam.dll`:** ours.
2. **Valve's library:** one per RID.
3. **Nothing else.** `steam_appid.txt` is for development only, and `Yeti.Build` **excludes** it from publish output unless `YetiSteamAppIdFile=true`, as Valve advises.

### 5.5 Steps

| Step | Owner | Size | Depends on | Parallel with |
|---|---|---|---|---|
| **ST1** `IAchievements`/`IRichPresence` in Core with no-op defaults (core, S); `Yeti.Steam` with `ISteamApi` + flat P/Invoke, lazy loading, `SteamPlugin`, manual dispatch pump, achievements and stats with batching, rich presence, overlay; tests on the fake | tools-engineer (Core part: core-engineer) | M | rule-8 exception approved | everything except Yeti.Build edits |
| **ST2** `SteamCloudStorage` + key filter, Auto-Cloud guide section, `Yeti.Build` `YetiSteamSdk` copy and `steam_appid.txt` exclusion, `check-headless` opt-in, a sample: Platformer gets an achievement and rich presence behind a `--steam` flag. Manual test with AppId 480 | tools-engineer | S–M | ST1 | MO3 must not edit `Yeti.Build.targets` at the same time |

### 5.6 Risks
- **SDK drift:** the flat API changes accessor names between SDK versions (for example `SteamAPI_SteamUserStats_v013`). We pin one SDK and test it. A game using a newer `steam_api` keeps working because Valve keeps old exports, but it isn't tested. The guide states the tested version.
- **The overlay on SDL3/Vulkan** needs Steam's Vulkan layer, which only works when Steam launches the game. Untested in CI by nature; a human check.
- **No automated end-to-end test** against real Steam (it needs a logged-in client). The fake covers the logic, and a scripted manual check covers the rest.

---

## 6. macOS

### 6.1 Design
- **GPU:** `SDL_CreateGPUDevice(SDL_GPU_SHADERFORMAT_SPIRV | SDL_GPU_SHADERFORMAT_MSL, ...)`. On macOS, SDL picks its Metal driver, and the device asks `SDL_GetGPUShaderFormats` which shader form to hand over.
- **Shaders (S1 extended):** GLSL → SPIR-V (glslang, as now) → **MSL** (SPIRV-Cross).
  - **Checked:** the native `spirv-cross` libraries in `Vortice.SpirvCross` 1.7.0 export the MSL entry points (`spvc_compiler_msl_add_resource_binding` and others) for win-x64 and osx, and the managed wrapper binds them.
  - **Options:** MSL 2.1, platform macOS.
  - **Resource indices** follow SDL's documented MSL rules. Sampled textures come first in `[[texture]]` and samplers in the same order in `[[sampler]]`, starting at 0 in ascending logical-unit order per stage, which matches the SPIR-V order already used. The uniform block is `[[buffer(0)]]` per stage. Vertex input uses `[[stage_in]]`, so SDL's vertex buffers at `[[buffer(14+)]]` don't collide.
  - **Entry point:** SPIRV-Cross renames `main` to `main0`, and the device passes that name.
  - **Caching:** MSL text is cached next to the SPIR-V in the shader disk cache. The key gains the output format. The embedded seed stays SPIR-V, and MSL is generated from it at load (milliseconds).
- **Conventions:** SDL's GPU API presents one coordinate model across Vulkan, D3D12 and Metal, so D-074's flipped-framebuffer layout (negated clip Y, inverted front face, flipped blit) should carry over unchanged. **This must be proven** with the goldens on a real Mac within the M20 tolerance.
- **Natives:**
  - **New package:** `SDL3-CS.MacOS` 3.4.20 (osx-arm64 and osx-x64; `libSDL3.dylib` is 2.91 / 3.11 MB, and the package ships it twice, as `.dylib` and `.0.dylib`).
  - **Already in packages we ship**, currently pruned: Glslang.NET 1.2.0 (`libglslang.dylib` 9.65 MB arm64, 10.16 MB x64), Vortice.SpirvCross 1.7.0 (`runtimes/osx/native/libspirv-cross.dylib` 7.56 MB, one universal file), and Raylib-cs 8.1.0 (`libraylib.dylib` 3.61 MB per arch, used for audio and decoding on SDL3).
  - `YetiSdl3NativeRids` gains `osx-arm64;osx-x64;osx`.
- **The raylib backend on macOS** runs on Apple's deprecated GL 4.1, which has no BPTC, so BC7 uses the CPU fallback there. It is **best effort**. The SDL3/Metal backend is the macOS default, set by the template's `ClientBackends` registration.
- **Paths:**
  - **Data:** on macOS, `DataDirectory` defaults to `~/Library/Application Support/<Name>` (Apple's convention). Check what `Environment.SpecialFolder` returns on .NET 10 for macOS, and set it explicitly.
  - **Assets:** `AssetConfig.Root` detects a bundle: when the app runs from `*.app/Contents/MacOS/`, the root is `Contents/Resources/assets`.
- **App bundle (`Yeti.Build`):**

```
Game.app/Contents/
  Info.plist          CFBundleExecutable, CFBundleIdentifier (YetiMacBundleId), CFBundleShortVersionString
                      (YetiAppVersion), LSMinimumSystemVersion (12.0), NSHighResolutionCapable, LSApplicationCategoryType
  MacOS/              the apphost, managed DLLs, every .dylib (code only: codesign seals MacOS/ as code)
  Resources/          assets/ or assets.yetipak, <Game>.icns (YetiMacIcon; converted from a PNG with iconutil on a Mac host)
```

  - **Properties:** `YetiRids` accepts `osx-arm64` and `osx-x64`, and `YetiMacBundle=true` (default for osx RIDs) produces the bundle.
  - **Universal binaries** (lipo of the apphost and every dylib) come later. M21 publishes per architecture, arm64 first.
- **Signing and notarization:** only on a macOS host. These are the game's credentials, so Yeti only provides the properties.
  - **Without an identity:** `codesign --force --timestamp=none --sign -` (ad-hoc) on every Mach-O, inside-out, then the bundle. Apple silicon refuses to run unsigned arm64 code.
  - **With `YetiMacSignIdentity`** (a "Developer ID Application: …" identity): `codesign --force --options runtime --timestamp --entitlements <YetiMacEntitlements> --sign <identity>`, inside-out.
  - **Default entitlements** for the .NET hardened runtime: `com.apple.security.cs.allow-jit`, plus `allow-unsigned-executable-memory` if CoreCLR needs it (check). No `disable-library-validation`, because every dylib is signed with the same identity.
  - **With `YetiMacNotaryProfile`** (a `notarytool store-credentials` keychain profile): `ditto -c -k --keepParent Game.app Game.zip`, then `xcrun notarytool submit Game.zip --keychain-profile <profile> --wait`, then `xcrun stapler staple Game.app`.
  - **Distribution:** outside the Mac App Store, Gatekeeper requires Developer ID plus notarization for downloaded apps. Steam-installed games are not quarantined in practice, but notarizing is still Valve's advice. The guide covers both.
- **CI (`macos-latest`, Apple silicon, macOS 15):**
  - **Can test:**
    - `dotnet build`, the full headless test suite, the server smoke runs, `check-headless`, `check-sdk-boundary` and `dotnet pack`
    - **MSL translation of every engine shader**, plus compiling the generated MSL with `xcrun -sdk macosx metal -c`. This needs Xcode's Metal toolchain; on newer Xcode it may need `xcodebuild -downloadComponent MetalToolchain` first.
    - the `.app` layout and `codesign --verify --deep --strict` on an ad-hoc-signed publish
    - natives loading (SDL3 without a window, glslang, SPIRV-Cross, raylib audio set to no device)
  - **Can't test reliably:** a windowed run, the goldens, or Metal rendering. Hosted Apple silicon runners are virtual machines: GitHub advertises GPU acceleration, but users report Metal and MPS failing there. A best-effort `--smoke` step runs with `continue-on-error` until it proves stable.
  - **Never tested:** notarization (it needs Apple credentials as secrets), Gatekeeper on first launch, the Steam overlay, and DPI on real Retina displays. These are human checks on a real Mac.

### 6.2 Library options

| Need | Package (date) | Licence | osx natives | Verdict |
|---|---|---|---|---|
| SDL3 natives | **`SDL3-CS.MacOS` 3.4.20** (2026-11-06) | zlib (SDL and bindings) | osx-arm64 2.91 MB, osx-x64 3.11 MB (each twice) | **Recommended:** the same author, version and build as the approved `.Windows`/`.Linux` packages. It is a new package id, so D-074's rule says it needs approval |
| GLSL → SPIR-V | `Glslang.NET` 1.2.0 (approved) | MIT wrapper; glslang BSD-3/Apache-2.0 | 9.65 / 10.16 MB | Already shipped, just un-pruned |
| SPIR-V → MSL | `Vortice.SpirvCross` 1.7.0 (approved) | MIT; SPIRV-Cross Apache-2.0 | 7.56 MB universal | Already shipped; MSL exports checked |
| Audio and decoding | `Raylib-cs` 8.1.0 (in the stack) | zlib | 3.61 MB per arch | Already shipped (D-074 review: never pruned) |
| Alternative: SDL_shadercross | (SDL satellite library) | zlib | none on NuGet | **No:** SPIRV-Cross already does this |

### 6.3 Steps

| Step | Owner | Size | Depends on | Parallel with |
|---|---|---|---|---|
| **MO1** MSL path in the SDL3 shader compiler and cache, Metal device creation and format choice, `SDL3-CS.MacOS` + native RIDs, the bundle-aware `AssetConfig.Root` and macOS `DataDirectory`, the raylib-on-macOS best-effort note | client-engineer (DataDirectory: core edit) | M | approval; **after the SDL3 perf work and CT1** (same device files) | CT4, FB2, ST* |
| **MO2** `macos-latest` CI job: build, tests, server smokes, checks, pack, MSL translate-all + `metal -c`, native-load probe, best-effort smoke | qa-engineer | S | MO1 | MO3 |
| **MO3** `Yeti.Build` `.app` bundle, Info.plist, icns, ad-hoc and Developer ID signing, notarization properties, PUBLISHING.md, the publish e2e on the macOS job | tools-engineer | M | MO1 | MO2 (but not alongside ST2 or CT3 in `Yeti.Build.targets`) |
| **MO4** Human check on a real Mac: samples on SDL3/Metal, goldens within tolerance, Retina DPI, a signed and notarized build | human | n/a | MO1–MO3 | n/a |

### 6.4 Risks
- **No Mac available to the team** (Q7). Without one, Metal rendering is unproven, and the most CI can show is that the shaders translate and compile.
- **MSL edge cases:** sampler arrays split by S1, `uvec4` bone inputs, `gl_InstanceID` with `firstInstance` (SPIRV-Cross's `msl_options.enable_base_index_zero`). Each engine shader is translated and Metal-compiled in CI to catch these.
- **Hardened runtime and the JIT:** a missing entitlement only shows up after notarization. The step tests a Developer ID build on the maintainer's Mac before calling MO3 done.
- **CI cost:** macOS minutes count 10× on private repositories (free on public ones). If the repository is private, run the macOS job on `main` pushes and on PRs labelled `macos` only.

---

## 7. Ordered M21 plan

**Lanes.**
- **Running now:** client-engineer, on the SDL3 perf work and the lavapipe CI job.
- **Rough edges:** the various owners.
- **Constraints:**
  - Every step that touches `Sdl3GpuDevice`/`GlDevice` (CT1, MO1) waits for the perf work to merge.
  - `Yeti.Build.targets` is edited by one step at a time (CR3, CT3, ST2, MO3).
  - Each lane runs in its own worktree (AGENTS "Builds").

| Order | Step(s) | Lane | Needs approval? | Notes |
|---|---|---|---|---|
| 0 | M20 hardening (lavapipe green, SDL3 perf, SDL3 human-check list) and the rough-edges list | client / owners | no | In progress. The perf work must merge before CT1 and MO1 |
| 1 | **CR1 → CR2 → CR3** | core | no | Starts at once: no library. CR3's marker is reused by SR3 |
| 1 | **SR1 → SR2** | core (after CR1; or a second core worktree in parallel with CR*) | no | Touches `InputAction`, so it must not overlap with any rough-edge work on input |
| 1 | Human approvals (§8) | human | n/a | Asked now, so lanes 2–3 aren't blocked |
| 2 | **CT1 → CT2** | client (after the perf merge) | bcdec port | |
| 2 | **SR3, SR4** | client (after CT2, or a second client worktree) | no | SR3 needs CR3 for the guard |
| 2 | **CT3** (with the `Yeti.Import` skeleton) | tools | BCnEncoder.Net | Then `Yeti.Build` passes to ST2 or MO3 |
| 2 | **ST1** | tools (or a second tools worktree) | Valve exception | Core interfaces: a small core edit |
| 3 | **FB1 → FB2** | qa + tools | ufbx | FB1 needs the CT3 skeleton |
| 3 | **SR5** | tools | no | Needs SR2–SR4 |
| 3 | **CT4** | client | no | Needs CT2, and SR3 for the tier budget |
| 3 | **MO1 → MO2, MO3** | client, qa, tools | SDL3-CS.MacOS | MO1 after CT1 |
| 3 | **ST2** | tools | (covered) | `Yeti.Build` slot after CT3 |
| 4 | Docs: guides "Settings and rebinding", "Crash reports", "Textures and import", "FBX", "Steam", "macOS"; DocFX 0 warnings | orchestrator + authors | no | Every milestone updates the guides |
| 5 | **Integration:** the full check list once (build, format, tests, goldens incl. the new BC and FBX scenes, Forest `--smoke-flow`, headless and boundary checks, pack, publish e2e on 3 OSes) | qa | no | Once only (AGENTS verification budget) |
| 6 | `pr-reviewer` pass, fixes, PR merged on green CI with the maintainer's OK; MO4 and the Steam manual check as human checks | orchestrator | n/a | |

**Critical path:** SDL3 perf merge → CT1 → MO1 → MO2/MO3 → MO4. Everything else fits in parallel around it.

---

## 8. Approvals needed from the maintainer

| # | Library or redistributable | Licence | What ships, and where | Recommendation |
|---|---|---|---|---|
| A1 | **`BCnEncoder.Net` 2.3.0** (+ dependency `CommunityToolkit.HighPerformance` 8.4.0) | MIT OR Unlicense (+ MIT) | **Nothing in games.** Build and import time only, in `Yeti.Import` and the `yeti-import` tool inside `Yeti.Build` | **Approve** |
| A2 | **bcdec**, ported to C# (iOrange/bcdec) | MIT or Unlicense | About 1k lines of C# in `Yeti.Client` (the runtime CPU fallback for BCn). The licence notice goes in `THIRD-PARTY-NOTICES` | **Approve** |
| A3 | **ufbx** v0.23.2 (vendored C) + our `yeti_fbx.c` shim, built by our CI | MIT or Unlicense | Natives (about 1 MB per RID) in `Yeti.Import.Fbx`, a build-time package. **Not in games** unless a game opts into runtime FBX | **Approve** |
| A4 | **Valve Steamworks redistributable** (`steam_api64.dll`, `libsteam_api.so`, `libsteam_api.dylib`; SDK 1.65 tested) | **Proprietary** (Steamworks SDK Access Agreement): **a rule-8 exception** | Only in **Steam games' publish output**, copied by `Yeti.Build` from the developer's own SDK folder. Never in the Yeti repo, packages or CI artifacts | **Approve the exception, scoped exactly as in §5.4** |
| A5 | Steam binding: **none** (our own flat-API P/Invoke) | Ours | `Yeti.Steam.dll` | **Approve.** Alternative: `Steamworks.NET` 2024.8.0 (MIT), if the maintainer prefers a proven binding over about 45 of our own signatures |
| A6 | **`SDL3-CS.MacOS` 3.4.20** | zlib | `libSDL3.dylib` (osx-arm64/x64) in macOS games | **Approve** (same family as D-074's approved packages) |
| A7 | macOS natives of already-approved packages: Glslang.NET 1.2.0, Vortice.SpirvCross 1.7.0, Raylib-cs 8.1.0 | BSD-3/Apache-2.0, Apache-2.0, zlib | Their osx dylibs, no longer pruned, in macOS games | **Confirm** (no new package) |
| A8 | **CI and host tools:** the GitHub `macos-latest` runner; Xcode tools (`codesign`, `notarytool`, `stapler`, `metal`, `iconutil`) | n/a (host tools, not shipped) | Nothing ships | **Approve** |
| n/a | Not recommended (for the record): AssimpNetter 6.0.6 (FBX fallback, if A3 is refused), Silk.NET.Assimp, Ufbx.NET, YellowDogMan.Compressonator.NET, YellowDogMan.bc7enc.NET, BasisUniversal.NET, Facepunch.Steamworks, Steamworks.NET.AnyCPU | | | **Don't approve** now |

---

## 9. Open questions (each with a recommendation)

1. **Q1. Does input rebinding persist per local player profile or only per OS user?** *Recommendation:* per profile, with `"default"` for single-player. It costs one key segment and enables split-screen.
2. **Q2. Should the default settings UI ship as a prefab in `Yeti.Client`, or as a separate `Yeti.SettingsMenu` package?** *Recommendation:* in `Yeti.Client`, behind `SettingsMenuPlugin`. It is small and pure UI, so another package isn't worth its upkeep.
3. **Q3. Should crash reporting be on by default?** *Recommendation:* yes, writing local files only (never uploading), with `DefaultPlugins.CrashReports` to turn it off. A shipped game without crash files is the worse default.
4. **Q4. Should texture compression be on by default for 3D projects?** *Recommendation:* yes for publish (`YetiTextureCompression=bc` in the 3D template), off in dev runs. The 2D template stays `none`.
5. **Q5. Will the team maintain a native build (ufbx) in CI?** *Recommendation:* yes: one C file, a pinned tag, hashes re-verified. If not, the fallback is AssimpNetter 6.0.6 (an MIT wrapper of BSD-3 Assimp; 6–15 MB per RID), still at import time only.
6. **Q6. For Steam, our own binding or Steamworks.NET?** *Recommendation:* our own (A5). If the maintainer wants less code to own, use Steamworks.NET 2024.8.0 and accept SDK 1.60 and its per-RID assemblies.
7. **Q7. Does the maintainer have a Mac (Apple silicon) for MO4?** *Recommendation:* if not, ship macOS as **"experimental: CI-built, shaders verified, not visually verified"** in M21, and keep the maintainer check open. Don't buy cloud Mac time for it yet.
8. **Q8. Universal macOS binaries, or arm64 only?** *Recommendation:* arm64 only in M21 (`osx-x64` can be published separately); universal binaries later if a game asks.
9. **Q9. Should published games encode textures on the player's machine if a product is missing?** *Recommendation:* no. `yeti-import` never ships, and a missing product falls back to the source PNG with a warning.
10. **Q10. Should the native-crash environment variables be set by a relaunch of the game itself?** *Recommendation:* no, too fragile, especially with the Steam overlay. Use the session marker + memory-mapped ring for clients, and the Dockerfile `ENV` for servers. Revisit if crash data from players proves too thin.
11. **Q11. Should graphics settings ever sync through Steam Cloud?** *Recommendation:* no (the default key filter excludes them). They describe the machine, not the player.
12. **Q12. Decision numbers.** *Recommendation:* record this spike as **D-075** (shipping essentials), with addenda per feature as they land, as D-073 and D-074 did.

---

## Sources checked (2026-12-19)

- **NuGet registration and nupkg contents** (versions, dates, licences, RIDs, native sizes):
  - `BCnEncoder.Net`, `YellowDogMan.bc7enc.NET`, `YellowDogMan.Compressonator.NET`, `BasisUniversal.NET`/`.Native`
  - `ufbx.net`, `AssimpNetter`, `Silk.NET.Assimp`, `Ultz.Native.Assimp`
  - `Steamworks.NET`, `Steamworks.NET.AnyCPU`, `Facepunch.Steamworks`, `Facepunch.Steamworks.Library`
  - `SDL3-CS`, `SDL3-CS.MacOS`, `Raylib-cs`, `Glslang.NET`, `Vortice.SpirvCross` (its MSL exports checked in the binaries)
- **GitHub repositories and releases** (activity, tags, licences): ufbx/ufbx, CeSun/Ufbx.NET, BinomialLLC/basis_universal, richgel999/bc7enc_rdo, GPUOpen-Tools/compressonator, Nominom/BCnEncoder.NET, iOrange/bcdec, rlabrecque/Steamworks.NET, Facepunch/Facepunch.Steamworks, Saalvage/AssimpNetter, assimp/assimp, edwardgushchin/SDL3-CS.
- **Documentation:**
  - [.NET: collect dumps on crash](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/collect-dumps-crash)
  - [SDL_CreateGPUShader (MSL and SPIR-V binding rules)](https://wiki.libsdl.org/SDL3/SDL_CreateGPUShader)
  - [SDL_GetGPUDeviceProperties (SDL 3.4)](https://wiki.libsdl.org/SDL3/SDL_GetGPUDeviceProperties)
  - Reports on hosted macOS runners and Metal: [runner-images #9254](https://github.com/actions/runner-images/issues/9254), [pytorch #125197](https://www.github.com/pytorch/pytorch/issues/125197), and [GitHub's M1 runner announcement](https://github.blog/news-insights/product-news/introducing-the-new-apple-silicon-powered-m1-macos-larger-runner-for-github-actions/)
