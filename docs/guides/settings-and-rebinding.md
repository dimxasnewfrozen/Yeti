# Settings and rebinding

Every released game needs a settings screen: resolution, fullscreen, quality, volumes and controls the player can change. Yeti gives you the pieces as opt-in plugins. The settings are plain classes saved through `ISaveStorage`, input bindings are plain values the player can rebind, and an optional binder wires a settings screen you lay out yourself. The engine provides the mechanism; the look, the wording and the quality presets stay yours.

All of this is headless except the graphics settings and the menu, so a dedicated server can keep using the same input code.

## Quick start

Add the plugins you want. `GraphicsSettingsPlugin` goes **before** `ClientPlugin`, so the window opens with the saved size, mode, MSAA and backend:

```csharp
var app = new App(new AppConfig { Name = "My Game" });
app.AddPlugin(new GraphicsSettingsPlugin())        // settings/graphics.json
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
    .AddPlugin(new AudioSettingsPlugin())           // settings/audio.json
    .AddPlugin(new InputBindingsPlugin())           // settings/input/default.json
    .AddPlugin(new SettingsMenuPlugin());           // binds settings screens
```

Each plugin adds a resource you can use without any menu:

| Resource | What it holds |
|---|---|
| `Settings<GraphicsSettings>` | Size, display mode, monitor, vsync, frame cap, MSAA, quality tier, backend |
| `Settings<AudioSettings>` | A volume and a mute per audio bus, by bus name |
| `InputBindings` | The player's rebinds of the app's `InputActions` |
| `GraphicsSettingsState` | What the app launched with, and what waits for a restart |
| `QualityTiers`, `RenderQuality` | The quality tiers and the caps the renderers read |

## Saving only what the player changed

The settings files hold only the values the player changed. Every `GraphicsSettings` field is optional: `null` means "the game's default", taken from your `WindowConfig`. When you ship a new default, it reaches every player who never touched that value.

This works for any settings class of your own too. Store it under its own key, so it never overwrites the game's `settings.json`:

```csharp
public sealed class GameplaySettings
{
    public float MouseSensitivity = 1;
    public bool InvertY;
}

app.AddSettings<GameplaySettings>("settings/gameplay.json", changesOnly: true);
var gameplay = app.Resources.Get<Settings<GameplaySettings>>();
gameplay.Value.InvertY = true;
gameplay.Save(); // writes { "InvertY": true }
```

With `changesOnly`, objects and dictionaries are compared member by member, and loading lays the file over a fresh default object.

## Graphics settings

Change `Value`, then call `Save()`, or `NotifyChanged()` to preview without saving. The plugin watches `Settings<T>.Version` and applies the change at the next frame:

```csharp
var graphics = app.Resources.Get<Settings<GraphicsSettings>>();
graphics.Value.Mode = WindowDisplayMode.Borderless;
graphics.Value.VSync = false;
graphics.Value.Quality = "Medium";
graphics.NotifyChanged();      // a preview: applied now, saved later
```

- **Applied live:** `Width`/`Height` (physical pixels), `Mode`, `Monitor`, `VSync`, `TargetFps`, `Quality`, `Anisotropy`, `RenderScale`, `RayTracing`, `TextureStreaming` and `TextureBudgetMegabytes`.
- **`Anisotropy`** (1 off, 2, 4, 8 or 16; `null` = the tier's) sets anisotropic texture filtering, which keeps textures seen at a grazing angle sharp: distant terrain, floors, roads. The player's value wins over the tier's `QualityTier.Anisotropy` (see [Anisotropic filtering](textures-and-import.md#anisotropic-filtering)).
- **`TextureStreaming`** and **`TextureBudgetMegabytes`** (`null` = the game's or the tier's) turn [texture streaming](textures-and-import.md#streaming) on or off and set its memory budget. They win over what the game sets. Applied live on native Vulkan; on SDL3 and raylib, turning it on or off affects textures loaded afterwards.
- **`RayTracing`**: `false` turns ray tracing off, whatever the game or a scene asks for. `null` or `true` leaves it to them and to the quality tier.
- **`RenderScale`** (1 native, down to 0.25; `null` = the tier's) renders 3D at that fraction of the window's width and height and rebuilds the full image with temporal upscaling (cameras with temporal anti-aliasing on native Vulkan and SDL3). A menu can offer the presets `TemporalAntiAliasing.QualityScale` (0.77), `BalancedScale` (0.67) and `PerformanceScale` (0.5). The player's value wins over `QualityTier.RenderScale` (see [Temporal upscaling](post-processing.md#temporal-upscaling)).
- **Applied at the next launch:** `MsaaSamples` and `Backend`. `GraphicsSettingsState.PendingRestart()` lists those that differ from what the app launched with, so your menu can say "applies after restart".

If you build your own `WindowConfig` from the settings without the plugin, use `config.With(settings)`.

### Choosing the backend

Yeti's three backends are registered by name: `"vulkan"` (native), `"sdl3"` and `"raylib"`. The game's
default, when neither the game nor the settings name one, is the first of them this machine runs
(`ClientBackends.Default`; [the fallback chain](backends.md#the-defaults-fallback-chain)). A game registers its own, or replaces one, the same way:

```csharp
app.AddPlugin(new GraphicsSettingsPlugin { Backends = { ["mine"] = MyBackend.Create } });
```

A player who picks `"sdl3"` gets it at the next launch. **Crash-loop guard:** before opening a window on a backend the settings chose, the plugin stores a marker and removes it once the first frame is presented. If the marker is still there at the next launch, that backend never started (no Vulkan driver, say): the app starts on the game's default, clears the setting, logs a warning and reports the name in `GraphicsSettingsState.BackendFallback`. With crash reports on (the default), the guard asks them first: a launch that exited cleanly before presenting (say, a Steam restart) keeps the backend, while one that left a stale session marker (a native crash, a kill, a hang the player ended) or wrote a crash report falls back. An exception that ends the game loop keeps the marker, and that crash report names the backend being tried (`client.backendTrial`).

### Quality tiers

A tier is data you own. The defaults are `Low`, `Medium`, `High` (the default tier) and `Ultra`; replace or edit them:

```csharp
var tiers = new QualityTiers(
[
    new QualityTier("Potato") { ShadowResolution = 512, ShadowCascades = 1, Ssao = false, Gtao = false, Bloom = false, ScatterDensity = 0.3f },
    new QualityTier("Pretty") { Apply = a => a.Resources.Get<Lods>().ImpostorsEnabled = false },
])
{ DefaultTier = "Pretty" };
app.AddPlugin(new GraphicsSettingsPlugin { Tiers = tiers });
```

The current tier writes `RenderQuality`, which the renderers read: shadow resolution, cascades and distance, SSAO, bloom, LOD bias, scatter density, cull distances and the particle limit and the features below. Caps never raise your own settings (a 4096 cap leaves a 2048 shadow map alone), and scene data is never rewritten. `QualityTier.Apply` runs your own knobs, and `TextureBudgetBytes` (256 MiB Low, 512 MiB Medium, 1 GiB High, 2 GiB Ultra) is the budget [texture streaming](textures-and-import.md#streaming) follows unless the game sets `TextureStreaming.BudgetBytes`.

The flags of the default tiers. A flag only **allows** a feature: it still runs only where your camera or `Lighting` turns it on and, where the backend can ([What runs where](gpu-effects.md#what-runs-where)). A `QualityTier` you create yourself starts with every flag allowed (the High column, with `DepthOfField` allowed too).

| `QualityTier` field | Low | Medium | High | Ultra | Gates |
|---|---|---|---|---|---|
| `Ibl` | on | on | on | on | [image-based lighting](rendering-and-shadows.md#image-based-lighting) |
| `IblSpecular` | off | on | on | on | the sky's and the probes' reflections |
| `ReflectionProbes` | off | on | on | on | [reflection probes](rendering-and-shadows.md#reflection-probes) |
| `Gtao` | off | on | on | on | GTAO ([ambient occlusion](sky-and-atmosphere.md#ambient-occlusion)); `Ssao` is off on Low and Medium |
| `ExposureHistogram` | off | off | on | on | the compute histogram meter (lower tiers average with fragment passes) |
| `DepthOfField` | off | off | off | on | [depth of field](post-processing.md#depth-of-field) |
| `Taa` | off | on | on | on | [temporal anti-aliasing](post-processing.md#temporal-anti-aliasing-and-screen-space-reflections) |
| `Ssr` | off | off | on | on | screen-space reflections |
| `SsrFullResolution` | off | off | off | on | reflections in `SsrResolution.Auto` trace at full resolution, else half |
| `ClusteredLighting` | off | off | on | on | [clustered lighting](rendering-and-shadows.md#clustered-lighting) in `ClusteredLightingMode.Auto` |
| `VolumetricFog` | off | off | on | on | [volumetric fog](sky-and-atmosphere.md#volumetric-fog) in `VolumetricFogMode.Auto` |
| `VolumetricFogFullResolution` | off | off | off | on | the fog's full froxel grid in `VolumetricFogResolution.Auto`, else half |
| `GpuParticleCapacity` | 0 | 0 | 1,000,000 | 2,000,000 | [GPU particles](gpu-effects.md#gpu-particles); 0 runs GPU emitters on the CPU |
| `GpuFoliageInstances` | 0 | 0 | 524,288 | 1,048,576 | [GPU foliage](gpu-effects.md#gpu-foliage); 0 places every layer on the CPU |
| `FoliageDensity` | 0.4 | 0.7 | 1 | 1.25 | multiplies every foliage layer's density |
| `FoliageDistance` | 0.6 | 0.8 | 1 | 1.25 | multiplies foliage rings and draw distances |
| `Anisotropy` | 2 | 4 | 8 | 16 | [anisotropic filtering](textures-and-import.md#anisotropic-filtering) of tiling, mipmapped textures; `GraphicsSettings.Anisotropy` overrides it |
| `ContactShadows` | off | on | on | on | [contact shadows](rendering-and-shadows.md#contact-shadows) |
| `RayTracedShadows`, `RayTracedAmbientOcclusion` | off | off | on | on | [ray tracing](ray-tracing.md) effects in `RayTracedEffectMode.Auto` |
| `RayTracedReflections`, `RayTracedGlobalIllumination` | off | off | off | on | the same |
| `RenderScale` | 1 | 1 | 1 | 1 | [temporal upscaling](post-processing.md#temporal-upscaling) for TAA cameras that leave theirs at 0; `GraphicsSettings.RenderScale` overrides it |
| `TextureStreaming` | off | off | off | off | [texture streaming](textures-and-import.md#streaming), within `TextureBudgetBytes`; `GraphicsSettings.TextureStreaming` overrides it |

PBR lighting itself is on at every tier; `Lighting.Model` is your choice, not the tier's. `ClusteredLightingMode.On` and `VolumetricFogMode.On` ignore their tier flags, so a game that wants a feature at every tier can say so.

## Audio settings

`AudioSettings` maps bus names to volumes and mutes: `"Master"`, `"Music"`, `"Sfx"`, `"UI"` and any bus your game creates. They apply at the first frame (after your startup created its buses) and live whenever they change:

```csharp
var audio = app.Resources.Get<Settings<AudioSettings>>();
audio.Value.Volume["Music"] = 0.4f;
audio.Value.Muted["Sfx"] = true;
audio.NotifyChanged();
```

## Input bindings as values

> [!TIP]
> The game's own controls can be an asset, made in the editor's **Window > Input** ([Controls](gameplay.md#controls)). Its actions are ordinary `InputAction`s, and its controls are the defaults that players' changes are compared with and reset to.

`InputAction.Bindings` lists an action's bindings as `InputBinding` values. Each one is a shape (`Single`, `KeyAxis`, `KeyVector`, `Stick`, or a game `Source`) with up to four `InputControl` parts and a pad slot. A control is a key, a mouse button, a gamepad button, or a gamepad axis (whole, or one direction of it). The fluent `Bind(...)` calls build the same values:

```csharp
var actions = app.Resources.Get<InputActions>();
var jump = actions.Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
var move = actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left);

jump.SetControl(0, 0, InputControl.Of(Key.J));                           // Space becomes J
move.SetControl(0, 2, InputControl.Of(Key.Up));                          // the "up" part of WASD
jump.SetBinding(1, InputBinding.Single(InputControl.Of(GamepadAxis.RightTrigger)));
jump.ResetBindings();                                                    // back to the game's defaults
```

The first edit captures the game's defaults (`DefaultBindings`). `InputBindingsPlugin` also captures them once the app has started, then loads the player's file. That file holds only the differences, with controls written as `Device:Name`, so new defaults you ship reach every action the player never touched:

```json
{ "version": 1, "actions": { "jump": [ { "index": 0, "controls": ["Keyboard:J"] } ] } }
```

Call `InputBindings.Save()` to write it.

**Actions defined later.** Rebinds of an action the game hasn't defined yet, such as `level2.interact` before level 2 loads, are kept (`InputBindings.PendingActions`) and written back by every `Save`, so a player's change is never lost. `InputBindingsPlugin` applies them at the start of the frame after the action is defined, once its fluent `Bind` calls have set its defaults. To apply them at once, call `InputBindings.ApplyPending()` right after defining the action. `ResetAll` (the menu's Defaults) drops them too, once saved. For local multiplayer, keep one `InputActions` per player and create one `new InputBindings(actions, storage, "p2")` per profile.

### Listening for a new control

`InputRebinder` listens for the next **new** press: keys held when listening began don't count, and an axis must start at rest and pass `AxisThreshold` (0.6), with its direction. While it listens it captures every device, so neither gameplay nor the UI sees the press. Escape or Start cancels.

```csharp
var rebinder = app.Resources.Get<InputRebinder>();
rebinder.Begin(jump, bindingIndex: 0, part: 0);

// Later, in an Update system:
if (rebinder.Result is { Cancelled: false } result)
    rebinder.Apply(result, ConflictResolution.Swap); // or Clear, or Allow; or skip Apply to reject it
```

The rebinder never changes bindings on its own. `result.Conflicts` lists every other place that uses the control, but only among actions in the same `ConflictGroup`. The UI's `ui.*` actions are in `"ui"`, so binding Enter to "interact" doesn't conflict with `ui.submit`. `RebindOptions` limits devices, excludes controls and changes the cancel key.

### Showing controls

`InputNames` gives text and an icon key for any control or binding:

```csharp
var names = app.Resources.Get<InputNames>();
var glyph = names.Get(InputControl.Of(GamepadButton.RightFaceDown)); // "A" / "pad.xbox.a" on an Xbox pad
var text = names.GetText(move, 0);                                   // "W/A/S/D"
```

- **Gamepads:** labels follow the pad's layout (Xbox, PlayStation, Nintendo or generic). SDL3 reports it; on raylib it is guessed from the pad's name. Force one with `names.LayoutOverride`.
- **Keyboards:** on SDL3, letters and punctuation follow the player's keyboard layout (the W key reads "Z" on AZERTY). raylib doesn't know the layout and uses Yeti's English names.
- **Unambiguous names:** the D-pad reads "D-pad Left", a stick direction "Left Stick Left", and the arrow keys "Left Arrow", so a binding never just says "Left".
- **Localization:** the text is looked up as `input.` plus the icon key (`input.key.space`, `input.pad.ps.cross`) in your string tables. For gamepads, a key without the layout (`input.pad.dpad.left`, `input.pad.ls.up`, `input.pad.ls`) covers every layout at once. The icon key is stable, so you can map it to your own sprites.

An action's name comes from `names.ActionName(action)`: its `DisplayName` (looked up in the string tables when it is a key), or else the last segment of its `Name` made readable (`forest.fast-time` reads "Fast time"). Give your actions display names for real wording and translations:

```csharp
jump.DisplayName = "action.jump"; // "action": { "jump": "Jump" } in en.strings.json, "Springen" in de
```

## The settings menu

`SettingsMenuBinder` wires a screen you lay out with Yeti's game UI. It finds elements by `Name` under a root and skips any that are missing, so the look is entirely yours:

| Name | Element | What it does |
|---|---|---|
| `graphics.resolution`, `graphics.mode`, `graphics.msaa`, `graphics.quality`, `graphics.backend` | any, with `prev`/`next` buttons and a `value` text inside | Steps through the values; the backend shows its graphics API (`settings.backend.<id>`, else `SettingsMenuOptions.BackendName`: OpenGL for raylib, Vulkan (SDL3) or Metal for sdl3, Vulkan (native) for vulkan) |
| `graphics.vsync`, `audio.<bus>.mute` | `UiToggle` | On or off |
| `audio.<bus>` | `UiSlider` (0..1) | The bus volume |
| `bindings.list` and `bindings.row` | a container and a hidden row template with `label`, `binding0`, `binding1` | One row per rebindable action (one per part for WASD-style bindings, where a stick shows its direction); click a binding to rebind it. An empty cell reads "Unbound" in a muted colour and is clickable too: it adds a binding |
| `apply`, `revert`, `defaults` | buttons | Save; go back to what was saved; go back to the game's defaults (saved on Apply) |
| `status` | `UiText` | What waits for a restart, or a backend fallback |

Changes preview live and are saved only by Apply. `SettingsMenuLayout.Create` builds a plain layout with these names, which you can restyle or replace: a "Settings" heading over two columns, with a Graphics API choice when the game registered more than one backend. Pass the app so it can see the backends and the `Localizer` (or use `Create(world, buses, localizer, backendChoice)`):

```csharp
app.OnStartup(a =>
{
    var canvas = a.World.CreateEntity(new UiCanvas { SortOrder = 50 });
    var screen = SettingsMenuLayout.Create(a, ["Master", "Music", "Sfx"]);
    screen.Get<UiPanel>().Color = new Color(30, 20, 40, 240); // your colours
    canvas.AddChild(screen);
    a.Resources.Get<SettingsMenus>().Bind(screen, new SettingsMenuOptions
    {
        ResolveConflict = _ => ConflictResolution.Clear, // instead of swapping
    });
});
```

Its texts are localization keys with English fallbacks: `settings.title`, `settings.label.*` (`settings.label.backend` is "Graphics API"), `settings.backend.<id>`, `settings.mode.*`, `settings.quality.<tier>`, `settings.msaa.off`, `settings.part.*`, `settings.listening`, `settings.unbound` ("Unbound"), `settings.restart`, `settings.fallback`, `settings.apply`, `settings.revert` and `settings.defaults`. The Forest sample's pause menu has a Settings button that opens this layout restyled, with a Back button of its own, display names for its actions, and the HUD hidden while the menu is open (`samples/Forest/Forest.Client/SettingsScreen.cs`).

## Defaults and how to change them

| Default | Change it with |
|---|---|
| Storage keys `settings/graphics.json`, `settings/audio.json`, `settings/input/<profile>.json` | `GraphicsSettingsPlugin.Key`, `AudioSettingsPlugin.Key`, the profile name |
| Profile `"default"` | `new InputBindingsPlugin("p1")` |
| Tiers Low/Medium/High/Ultra, default High | `GraphicsSettingsPlugin.Tiers`, `QualityTiers.DefaultTier` |
| Anisotropic filtering 8× (the tier's: 2/4/8/16; 8 without tiers) | `GraphicsSettings.Anisotropy`, `QualityTier.Anisotropy`, `RenderQuality.Anisotropy` |
| Render scale 1 (native; every default tier) | `GraphicsSettings.RenderScale`, `QualityTier.RenderScale`, `RenderQuality.RenderScale`, per camera `TemporalAntiAliasing.RenderScale` |
| Texture streaming off; budget 256 MiB / 512 MiB / 1 GiB / 2 GiB (512 MiB without tiers) | `GraphicsSettings.TextureStreaming` and `TextureBudgetMegabytes`, `TextureStreaming.Enabled` and `BudgetBytes`, `QualityTier.TextureStreaming` and `TextureBudgetBytes` |
| Backends: `"vulkan"`, `"sdl3"`, `"raylib"` | `GraphicsSettingsPlugin.Backends` |
| Rebinding: all devices, Escape/Start cancel, axis threshold 0.6 | `RebindOptions` |
| Conflicts: within a `ConflictGroup` (`""`; the UI's `"ui"`), the menu swaps | `InputAction.ConflictGroup`, `SettingsMenuOptions.ResolveConflict` |
| Menu rows: rebindable actions outside `"ui"` | `InputAction.Rebindable`, `SettingsMenuOptions.ShowAction` |
| MSAA choices 0/2/4/8; resolutions that fit the monitor | `SettingsMenuOptions.MsaaChoices`, `SettingsMenuOptions.Resolutions` |
| Backend names: OpenGL (raylib), Vulkan (SDL3) or Metal (sdl3), Vulkan (native) (vulkan), else the id | `settings.backend.<id>` strings, `SettingsMenuOptions.BackendName` |
| Action names: the last segment of `Name`, readable | `InputAction.DisplayName` |
| The default layout's Graphics API row: only with two or more backends | `SettingsMenuLayout.Create(world, ..., backendChoice)` |

## Limits

- MSAA and the backend apply at the next launch.
- The resolution list is common 16:9 and 16:10 sizes that fit the current monitor; no backend lists display modes yet.
- Yeti's UI has no scrolling, so a binding list longer than its container is clipped. Lay it out with room for your actions, or filter them with `ShowAction`.
- The default layout's choices are buttons, not a dedicated choice widget.

## See also

- [Game UI](ui.md) for the widgets the menu is made of.
- [Localization](localization.md) for the string tables.
- [Choosing a backend](backends.md).
- API: [InputAction](xref:Yeti.Input.InputAction), [InputRebinder](xref:Yeti.Input.InputRebinder), [InputNames](xref:Yeti.Input.InputNames), [GraphicsSettings](xref:Yeti.Graphics.GraphicsSettings), [SettingsMenuBinder](xref:Yeti.UI.Settings.SettingsMenuBinder).
