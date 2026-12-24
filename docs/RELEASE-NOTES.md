# Release notes

Yeti is in preview (`0.1.0-preview`), so public API can still be removed. Each removal or deprecation is listed here.

## Unreleased (M25)

### Behaviour changes

- **The Lighting panel edits the scene** instead of the running app, so its changes are saved, undoable and restored by
  Stop. Scenes saved before look the same. See [A scene's look](guides/rendering-and-shadows.md#a-scenes-look).
- **Angles stored in radians show in degrees** in the inspector (`Transform2D.Rotation`, `NavAgent.AngularSpeed`, joint
  angles), and fields with known limits have sliders. Files and code keep their units.
- **Several selected objects are edited together** in the inspector; it used to edit only the active one.
- **TGA, HDR, PSD, PIC and PNM files** fail to load with a message that says so, and the editor no longer offers `.tga`
  as a texture. None of them ever decoded.
- **The parts of a linked prefab can be edited** in the editor: the instance keeps the difference. They used to be
  read-only, so `EditorContext.IsReadOnly` is now false for them (it still says so for replicated entities). Clicking a
  prefab in the view selects the instance first, then the part.
- **Field names read as words** in the inspector and the Lighting panel ("Ambient intensity"), with the code name in the
  tooltip. A field drawer (`EditorExtensions.AddFieldDrawer`) gets that label.
- A shadow distance or strength changed in place on an active `SceneSettings` now applies at once. It used to wait for
  another field to change.
- **Games built against the engine's source** (`YetiSource`) no longer copy the graphics backends' native libraries for
  platforms they don't support into `bin/`. A project that imported the two pruning targets itself can drop those lines.
- **YetiEditor loads its own `Yeti.AI*` and `Yeti.Dialogue*`**, as it does the other engine packages, so an
  `editorPlugins` project that references them uses the editor's copies.

- **macOS is no longer supported.** It was experimental and never tried on a real Mac. YetiEditor's Publish dialog offers Windows and Linux.
- **Steam stats that fail to send are sent again** after the interval, instead of being dropped.
- **Play in YetiEditor runs the whole Wildwood sample**: its forest, camera, controls, HUD and sounds were only in the client. See
  [Playing the whole game in YetiEditor](guides/editor.md#playing-the-whole-game-in-yetieditor) to do the same in your game.
- **Published games no longer contain paths of the machine that built them.** Stack traces show `/_/` for the game's folder.
  See [Publish defaults](PUBLISHING.md#publish-defaults).
- **Pressing on an asset or an object no longer selects it at once** in the editor; letting go without dragging does. So you
  can drag one onto a field of the object you are editing.

- **The Hierarchy's + button opens a menu**; **Empty Entity** in it does what the button did.

- **The 3D edit view shows the game camera's sky and post-processing**, so a level looks as it will in the game. **View > Camera's
  Look** switches it off (`EditorConfig.ShowCameraLook`).
- **The wheel zooms the 3D edit view towards the surface under the cursor**, and the view stays above terrains
  (`EditorConfig.Camera3DZoomsToCursor`, `Camera3DStaysAboveTerrain`). **F** on a terrain frames all of it.
- **The terrain paint brush covers with the way it makes**, not with time: at strength 1 one pass is enough. Quick strokes no
  longer leave gaps.
- **A new scatter set starts without a model** instead of a cube, and the Scatter panel is on the right.
- **Follow cameras ignore the trees and rocks of a scatter set** (`FollowCamera.AvoidsWalls`).
- Effects that are off start closed in the inspector.
- **Ctrl+S saves everything that is open:** animation graphs, behaviour trees, conversations, materials and other data files with
  unsaved changes, along with the scene, terrains and scatter sets. Edits of those now mark the scene as changed. Extensions join in
  with `EditorExtensions.AddSaveHook` and `EditorContext.MarkUnsaved`.
- **New objects appear in the middle of the part of the view that no panel covers.** **Empty Entity** has a transform, and is in the
  **Create** menu.
- **F frames an object with everything under it, between the panels**, and the 3D view turns around what is there.
- **Particles move in the edit view** (**View > Moving Effects**; `Particles.MovesWhilePaused`).
- **The Inspector** shows the transform first, scrolls to what you add, and keeps **Add Component** and **Add Script** in reach below.
- **A model with a `CameraOccluder` and no bounds of its own** is tested by its box instead of its bounding sphere.
- **Follow cameras look through what fades** (`CameraOccluder`) instead of moving in front of it
  (`GameplaySpace.CameraSeesThrough`).
- **Trees and rocks follow the ground** when the terrain under them is sculpted, in the same undo step.

### Fixed

- **Create Scene Look** and **Create Scene Settings** made an object that wasn't saved with the scene.
- Objects made or dropped in the 3D view land on terrains; they used to land at height 0, under them.
- **Rebuild & Reload** and adding a package no longer lose terrain and scatter strokes that weren't saved, and painting marks the
  scene as changed.
- Right-clicking a state in the Animation Graph panel opens its menu.
- The Hierarchy keeps its order when Play stops.
- **Terrain layer edits can be undone:** adding, removing, texture, tiling, triplanar and the rest. Removing a layer moves the paint of
  the layers after it along with them; they used to swap looks.
- **Create > Player** or **Enemy** on top of a character no longer gives that character's model a collider, which threw it about.
- New objects are listed in the Hierarchy in the order they were made.
- A dialog that opens after a reload no longer brings another panel to the front.
- Selecting another file no longer drops the unsaved edits of the one before.
- The game's UI keeps to the part of the view that no panel covers, so its corners can be seen and edited.
- A game that pauses itself for its menu still shows through its own camera in the editor, and its buttons work. A game's Quit
  ends Play, and no longer the editor.
- Right-clicking a node or an output in the Dialogue panel opens its menu.
- A `PointLight` or `SpotLight` added in the Inspector is white and shines; it used to be black.
- An animation graph on a model under a `Yeti.Gameplay` character gets its `AnimationParameters` by itself.

### Added

- **A guide that builds a game in the editor**, [Build Forest, step by step](guides/build-forest/index.md): seven chapters, from an empty project to a published game.
- **Quests without code:** `Talk` makes somebody to talk to (**Create > Character to Talk To**), conversations give and take items and
  ask what the player has, and their variables decide what can be used (`UsableWhen`) and what the screen says (`ConditionalText`).
  `InteractPrompt` shows the key and what it does. In code, `DialogueRunner.Holds` asks a condition outside a conversation.
- **A HUD from the Create menu:** **Create > UI** has a health bar, item slots, a quest line, and text, panels, pictures and buttons.
  A script on a button gets `ButtonPressed`.
- **Menus and settings** in the new optional package `Yeti.Menus`: a main menu, a pause menu and a settings screen, made with one
  click each, with buttons that start, continue, save and quit. See [Menus and saved games](guides/menus.md).
- **Saved games:** `GameSaves` in `Yeti.Gameplay` saves where characters are, their health and items, who was defeated, what was
  taken, doors, the hour, checkpoints and dialogue variables, and brings them back on top of a fresh level.
- **Game > Add Tests** makes a test project with a first test, and **Game > Run Tests** runs it.
- **A default font:** `default-font.ttf` in the assets is used for all text that names no font (`WindowConfig.DefaultFont`,
  `Fonts.Default`).
- **The Dialogue panel follows the selection**, makes a conversation for the selected character, and keeps its tabs in sight.
- `App.ExitRequested`, `SceneManager.ActivePath` and `IdOf`, `UiScaleMode.Fit`, `PlayerHold`, `IEarlyPlugin`, and the environment
  variable `YETI_DATA` for a data folder of your own.
- **Paint and scatter over a whole terrain**: **Paint Everywhere** within slope and height limits, **Fill the Terrain** with the
  scatter brush's rules, and **Keep off layer** for paths. `TerrainBrushes.Paint` takes height limits.
- **Add Model...** in the Scatter panel, with levels of detail set up; file pickers for terrain layers and height maps; **Edit > Align
  With View**.
- **Make Solid** in the Scatter panel gives every scattered model a collider made from its shape, and **Edit > Make Solid** does it for
  the selected objects. **Edit > Drop to Ground** (End) puts objects on what is under them. Terrain layers have their **Surface** in
  the Terrain panel.
- **Effects and time in `Yeti.Gameplay`:** `DayClock`, and on clients `CombatEffects` (flash, sounds, sparks, damage numbers),
  `HealthBar`, `Footsteps` by surface and `LightFlicker`. **Create > Day and Night** and **Create > Effects > Fire**.
- **`AudioPlayer.PlayAt`** plays a sound once at a place in the world.
- **Ready-made behaviours** in the new optional package `Yeti.Gameplay`: player movement in 3D and 2D, a follow camera, health,
  teams and respawning, melee attacks and projectiles, pickups and inventories, doors, lifts and moving platforms, spawners, and
  enemies that patrol and chase. All set up in the inspector, headless but for the camera, and replaceable one rule at a time.
  See [Ready-made behaviours](guides/gameplay.md).
- **The Create menu** makes a working player, enemy, pickup, door and more, and adds the packages they need first. Games add
  their own with `EditorExtensions.AddCreateItem`; `EditorContext.AsOneStep` groups edits into one undo step.
- **The Input panel** (Window > Input) edits actions, controls and dead zones, saved as `controls.input.json` (`InputMap`,
  `AppConfig.InputMap`), which every app applies when it starts. See [Controls](guides/gameplay.md#controls).
- **`Window.MouseCaptured`** hides the cursor and reports the mouse's movement without end, for looking around. The raylib
  backend ignores it.
- **Models straight into a scene:** drag a model file into the 3D view or onto the Hierarchy. See
  [The editor](guides/editor.md).
- **Import files from anywhere** with **Import...** in the Assets panel and in asset fields, or by dropping them on the window.
  See [Importing files](guides/editor.md#importing-files).
- **Asset fields list the files that fit them**, behind the folder button.
- **Create, import and open scripts in YetiEditor.** See [Creating one](guides/scripts-and-data-assets.md#creating-one).
- **The Packages panel** in YetiEditor adds, sets up and removes physics, navigation, AI, dialogue, networking and Tiled
  maps with no code. It edits the project, builds and reloads, and can undo a change that doesn't build. Settings are a form
  saved in `yeti.project.json`. Games that add packages in code work as before, and code wins. See
  [Packages](guides/editor.md#packages).
- **A component whose package is missing says so** in the inspector and in Add Component, with a button that adds it. It
  used to look like any other component and do nothing.
- **`ProjectPackages`** (Core), which the generated code calls, and `AppConfig.UseProjectPackages` to leave those packages
  out of an app. A plugin created without settings (`AddPlugin<Physics3DPlugin>()`) now uses the project's. Your own plugins
  can do the same with `ProjectPackages.Settings`.
- **Parameterless constructors** for `NetServerPlugin`, `NetClientPlugin`, `AINavigationPlugin`, `DialogueUiPlugin` and
  `DialogueEditorPlugin`.
- **`[Range]`, `[Unit]` and the other inspector attributes** can also be put on properties, for settings classes.
- **`SceneLook`**, a client component beside `SceneSettings`: ground ambient, lighting model, light from the sky, shadow
  settings, contact shadows, volumetric fog, cut-out anti-aliasing, wind, ray tracing and variable-rate shading, saved
  with the scene, applied while it is active and given back after. A `PostProcess` on the same entity is the default of
  cameras without their own. Quality tiers and the player's settings still win.
- **Material files:** one `.material.json` shared by many objects, with `Materials`, `SharedMaterial`, `Material.Shared` and
  `Material.Overrides`. Every user follows a change at once. Also per material of a model (`ModelRenderer.Materials`), on
  scatter, foliage and mesh particles, and by path on terrain layers (`TerrainLayer.Material`; such terrains are saved as
  format 4). The editor creates, previews, duplicates and drops them, and finds their uses. See
  [Material files](guides/rendering-and-shadows.md#material-files).
- **Prefab overrides:** an instance of a linked prefab can have its own values, components, tags and scripts and stay
  linked, with revert and apply to the prefab. In code: `SceneOverrides`, `Scenes.CaptureOverrides`, `CheckOverrides`,
  `RevertOverrides` and `ApplyOverridesToSource`. Scenes saved before load unchanged. See
  [Change one instance of a prefab](guides/scenes-and-prefabs.md#change-one-instance-of-a-prefab).
- **`AssetReferences.Find`** lists the files that refer to an asset.
- **`GraphicsSettings.RayTracing`**, **`QualityTier.RayTracing`** and **`RenderQuality.RayTracing`**: a limit on ray
  tracing that wins over the game and its scenes.
- **Inspector attributes** for components, scripts and data assets: `[Range]`, `[Unit]`, `[Step]`, `[Header]`,
  `[ShowIf]` and `[Tooltip]`. Help comes from XML documentation comments. See
  [How fields look in the Inspector](guides/scripts-and-data-assets.md#how-fields-look-in-the-inspector). New projects
  write the documentation file; in an older one, set `GenerateDocumentationFile`.
- **Copy, paste and reset** component and script values, and reset one field, from right-click menus. See
  [The Inspector](guides/editor.md#the-inspector).
- **JPG textures** on every backend, in glTF models and in `yeti-import`.

## Unreleased (M24)

### Samples

- **`samples/Wildwood` replaces `samples/Showcase`:** a short playable forest hunt. The Showcase's feature switches,
  measurements and reference shots are in its developer panel (F1) and flags. The guided tour is gone.

### Behaviour changes

- **Anisotropic texture filtering is on by default** (8× on the High tier). Terrain layers and mipmapped, linearly
  filtered, tiling textures stay sharp at grazing angles on the native Vulkan and SDL3 backends; set
  `GraphicsSettings.Anisotropy`, `QualityTier.Anisotropy` or `RenderQuality.Anisotropy` (1 turns it off). See
  [Anisotropic filtering](guides/textures-and-import.md#anisotropic-filtering).

- **A crisper image with temporal anti-aliasing** (M24, the maintainer: "blurry"). The resolve reads its history with a
  Catmull-Rom filter, textures take a mip bias of -1 level while TAA runs (`TemporalAntiAliasing.MipBias`), and the
  defaults changed: `FeedbackMin`/`FeedbackMax` 0.88/0.97 → 0.82/0.95, `MotionRejection` 24 → 16 px, `Sharpness`
  0.25 → 0.75 (now the full 3x3 contrast-adaptive sharpening, which adds no halos). Set the old values on
  `TemporalAntiAliasing` for the previous look. See
  [Temporal anti-aliasing](guides/post-processing.md#temporal-anti-aliasing-and-screen-space-reflections).
- **Ambient occlusion is anti-aliased with the scene** (M24 A6b, native Vulkan and SDL3): on a camera with temporal
  anti-aliasing it now darkens the frame before the resolve instead of the resolved image, so it no longer draws
  stair-steps on near grass blades and other edges against dark, occluded backgrounds. Bloom, depth of field and
  screen-space reflections therefore see the occluded scene; auto-exposure still meters it without the occlusion.
  Cameras without temporal anti-aliasing are unchanged. Cut-out edges, widened blades and level crossfades also move
  their dither every frame on those cameras (native Vulkan), so it averages out instead of staying as a pattern. See
  [Temporal anti-aliasing](guides/post-processing.md#temporal-anti-aliasing-and-screen-space-reflections).
- **Ray-traced ambient occlusion no longer leaves black patches** (M24, native Vulkan) on uneven terrain and on trunks
  and limbs that sway in the wind. The ray-tracing scene split terrain cells along the other diagonal than the drawn
  terrain and collision do, so the traced ground lay over the drawn one; it now has the drawn triangles, which corrects
  every ray-traced effect there. Occlusion rays also pass through the back faces of one-sided surfaces. See
  [What is in the scene](guides/ray-tracing.md#what-is-in-the-scene).
- **Imported models' textures are mipmapped** on the native Vulkan and SDL3 backends: colour, normal and
  metal/roughness/occlusion textures get a mip chain generated at load, trilinear sampling and the anisotropy, instead
  of one point-sampled level, so models stop shimmering in the distance. glTF textures whose sampler asks for `NEAREST`
  keep their exact texels. See [Textures](guides/textures-and-import.md#mipmaps-for-loaded-images-and-models).
- **Terrain layers break up their repeat** (`TerrainLayer.AntiTiling`, on by default; GL excepted): two offset reads
  and a distant, larger scale, so far slopes lose their honeycomb. Set it to 0 on a layer to keep the old look. The
  `.terrain` format is version 3 (older files load). See [Anti-tiling](guides/terrain.md#anti-tiling).
- **glTF skins bind with their inverse bind matrices** (M24 A8) on every backend, as the spec says, instead of at the
  joints' rest pose. Characters whose rest pose differs from their bind pose no longer stay in a T-pose or twist; files
  whose two poses agree import as before. See [How a glTF skin is read](guides/animation.md#how-a-gltf-skin-is-read).
- **Animation clips end on their last key, and every root bone is placed by its parent node** (M24 A8, native Vulkan
  and SDL3). raylib's sampler, which the importer had ported, showed a channel's second key at and past its last one, so
  a one-shot clip such as a death snapped back towards its start (Wildwood's stag stood back up), and it placed only
  joint 0 in the armature's space, so IK and helper bones beside the hip collapsed. See
  [How a glTF skin is read](guides/animation.md#how-a-gltf-skin-is-read).
- **Animation clip and bone names are no longer cut to 31 bytes** (M24 A8, every backend and `AnimationTiming`):
  `CharacterArmature|Idle_Gun_Pointing` is found by that name. Names saved cut to exactly 31 characters (scenes,
  animation graphs, event tables) still find the first clip or bone they begin, so older assets keep loading.
  `AnimationTiming.MaxNameLength` now documents that old cut length.
- **Cut-out edges are anti-aliased** (M24 A1, native Vulkan): `Lighting.AntiAliasCutouts` is on by default. Surfaces with
  a `Material.AlphaCutoff` use alpha-to-coverage on cameras drawing into the multisampled window, and a dither that
  temporal anti-aliasing averages on cameras that run it; other cameras keep the plain alpha test. Set
  `Lighting.AntiAliasCutouts = false` for the old hard edges (it also turns blade widening off). See
  [Foliage](guides/foliage-and-wind.md#translucency-cut-out-edges-and-thin-blades).

- **The editor has a new look, "Graphite"**: Inter text, one theme for every panel (extension panels included), an icon per
  kind of entity, labels in one column in the inspector, asset tiles, and a shorter toolbar. Undo, Redo and Align moved to
  the new **Edit** menu, Grid and Hide HUD to **View**, the snap steps to the arrow beside the snap button, and the scene
  path to the scene's name in the toolbar. `EditorExtensions.AddEntityIcon<T>` gives your components an icon, and menu items
  added under Edit, View or Window now join the editor's own menus. Saved layouts are kept; delete `imgui.ini` (YetiEditor:
  `.yeti/layout.ini`) for the new default layout. See [The window](guides/editor.md#the-window).
- **Texture streaming keeps unneeded mips for 10 seconds** (`TextureStreaming.EvictAfterSeconds`) while the budget has room,
  instead of dropping them at once, and picks mips from the meshes' UVs instead of their bounding spheres. Only games
  that had turned streaming on see a difference.

### Added

- **Texture streaming for whole scenes** (M24 A7): on native Vulkan `TextureStreaming` now also streams PNG textures with
  `Trilinear` filtering, terrain layers and glTF models' material maps, with uploads split at the frame cap, new mips
  fading in, and a budget that softens everything in view evenly. New: `QualityTier.TextureStreaming`,
  `RenderQuality.TextureStreaming`, the player's `GraphicsSettings.TextureStreaming` and `TextureBudgetMegabytes`, and on
  `TextureStreaming` `Stats`, `Settled`, `Synchronous`, `Filter`, `EvictAfterSeconds`, `FadeSeconds` and
  `MaxConcurrentReads`. Still off by default. In a Wildwood playthrough a 64 MiB budget held 308 MiB of textures at the
  same frame time. See [Streaming](guides/textures-and-import.md#streaming).
- **Temporal upscaling** (M24, D-078): Yeti's own TAAU. `TemporalAntiAliasing.RenderScale` (per camera; 0 follows
  the quality), `RenderQuality.RenderScale`, `QualityTier.RenderScale` and the player's `GraphicsSettings.RenderScale`
  render the 3D scene below the output size and rebuild it in the TAA resolve; presets `QualityScale` 0.77,
  `BalancedScale` 0.67, `PerformanceScale` 0.5. Native Vulkan and SDL3; GL renders at the output size. Every default
  is 1, so nothing changes unless a game or player picks a scale. At 0.67 the Showcase's GPU frame drops from 10.7 to
  7.3 ms at 1600x900. `YETI_DEBUG_RENDER_SCALE` overrides the quality's scale for measurements. See
  [Temporal upscaling](guides/post-processing.md#temporal-upscaling).
- **`TextureFilter.Trilinear`** (M24): a full mip chain generated on the GPU as an image loads, sampled trilinear, so
  tiling photo textures stay calm in the distance and anisotropic filtering and the TAA mip bias reach them.
- **`TemporalAntiAliasing.MipBias`** and the `Default*` constants for the TAA settings; **`TerrainLayer.AntiTiling`**.

- **Foliage shading** (M24 A1): `Material.Translucency` (0, the default, to `Material.MaxTranslucency`, 4),
  `TranslucencyColor` and `Thickness` let sunlight through leaves and blades under PBR (native Vulkan and SDL3). On
  native Vulkan, `FoliagePrototype.RootOcclusion` darkens the base of dense plants, and `FoliagePrototype.BladeWidth` with
  `FoliageSettings.MinBladePixels` (1) widens distant blades to at least that many pixels on cameras with temporal
  anti-aliasing. All off until a material or prototype sets them. See
  [Foliage](guides/foliage-and-wind.md#translucency-cut-out-edges-and-thin-blades).
- **Hierarchical wind** (M24 A3): the `Wind` resource (direction, strength, travelling gusts) and `WindResponse` on
  `Material.Wind`, `ModelRenderer.Wind` and `FoliagePrototype.Wind`: trunk sway, branch bend and leaf flutter from the
  height or from wind-painted vertex colours, in the motion vectors and the shadow maps. Off by default; native Vulkan
  only. See [Wind](guides/foliage-and-wind.md#wind).
- **Contact shadows** (M24 A4): `Lighting.ContactShadows` (a `ContactShadows` struct: length, thickness, steps,
  intensity, distance) marches short screen-space rays towards the sun through last frame's depth and resolves the
  small contacts the cascades miss (grass on the ground, feet, stones). The darker of it and the cascaded or ray-traced
  shadow; translucent foliage keeps its back-lit glow. Off by default; native Vulkan only; off at the Low tier
  (`QualityTier.ContactShadows`). See [Contact shadows](guides/rendering-and-shadows.md#contact-shadows).
- **`ScatterPrototype.ShadowDistance`** (M24 A8): beyond it scatter and foliage instances still draw but cast no
  shadows (CPU and GPU paths; 0, the default, casts as far as they are drawn). **`ScatterPrototype.ForModel(model,
  detailDistance, drawDistance, shadowDistance)`** puts a model prototype on the LOD path in one call: the model, then
  an impostor baked from it, dithered in between and out at the draw distance. See
  [Model prototypes and shadow cost](guides/large-scenes.md#model-prototypes-and-shadow-cost).

## Unreleased (M23b)

### Behaviour changes

- **Post-processing passes have names in the render graph** (M23b B6): `temporal anti-aliasing`, `bloom`,
  `depth of field`, `exposure meter`, `post composite` and `post effect` (they were all `target`), so each has its own
  GPU time. Nothing draws differently.

- **Native Vulkan is the default backend on Windows and Linux** (D-077 Q4). Leaving `WindowConfig.Backend` out now
  gives the native Vulkan backend there, and SDL3 (Metal) on macOS; until now it gave raylib. The default is a chain,
  probed once before the window opens: native Vulkan when a GPU meets its baseline, else SDL3 when SDL's device can
  run (below the baseline, and on macOS), else **raylib** when the machine has no Vulkan driver at all (some VMs,
  remote desktop, old GPUs, CI with software OpenGL), with one log line saying which and why
  ([The default's fallback chain](guides/backends.md#the-defaults-fallback-chain)). A backend the game names is never
  switched; one the player picked in the settings goes through the crash-loop guard. The picture is
  the same to the eye (see [Known differences](guides/backends.md#known-differences)), and the advanced visuals that
  needed SDL3 (clustered lighting, TAA, SSR, volumetric fog, GPU particles and foliage) are now on by default where
  their `Auto` modes allow. **To keep raylib**, reference `Yeti.Backend.Raylib` and set
  `Backend = RaylibBackend.Create()`; the samples and `YetiEditor` take `--backend raylib`. See
  [Choosing a backend](guides/backends.md).
- **`Yeti.Client` now depends on `Yeti.Backend.Sdl3` and `Yeti.Backend.Vulkan`** (compile-private, like its raylib
  dependency), so a game gets their native libraries (SDL3, glslang, SPIRV-Cross, VMA); their `buildTransitive`
  targets keep only the win-x64, linux-x64 and macOS natives in `bin/`. A game that names a backend's type still
  references that backend's package directly.
- **`ClientBackends` registers Yeti's three backends by default** (`"vulkan"`, `"sdl3"`, `"raylib"`), so a settings
  menu with `GraphicsSettingsPlugin` offers the graphics API choice without registering them. Registering one of those
  names again replaces it.
- **The native backend** reads the engine shaders' per-draw data as uniform data and its textures through combined
  image-sampler slots (faster on the GPU; the same pixels), and its baseline adds `uniformBufferStandardLayout`, which
  every Vulkan 1.3 driver has.
- **The Showcase sample** runs on the engine's default backend instead of forcing SDL3, and builds GPU meshlets only
  with `--meshlets on`.
- **An infinite far plane on native Vulkan** (M23b B5c part 3). A perspective camera's depth there stores
  `near / distance`, so an object reaching past `Camera3D.Far` is drawn whole instead of cut at the far plane. `Far`
  stays the draw distance: objects beyond it are culled, and it still bounds the shadow cascades, light clusters and
  fog volume. `RenderPass.Projection` is the projection the GPU draws with, so its far plane is at infinity there. A
  custom shader that turns depth into distance with the camera's far distance needs the
  [unprojection or `near / (1 - yetiDepth(d))`](guides/backends.md#shaders-on-native-vulkan). SDL3 and raylib are
  unchanged.

### Added

- **`ClientBackends.Vulkan`, `ClientBackends.Sdl3`** (the backends' names) and **`ClientBackends.Default`** (the
  default backend's name on this machine: the backend the fallback chain picked).
- **`YETI_DEBUG_GPU_PASSES=N`**: on the native backend, logs the median GPU time of each render-graph pass over N
  frames ([Debug switches](guides/backends.md#debug-switches)).
- **GPU time per feature** (M23b B6): `GpuPassTimings` (with `GpuPassTimingsPlugin`) keeps the native backend's
  render-graph pass times over the last frames and answers by pass name or `prefix *` pattern, with the frame's total.
  `FrameTimeProbe.Passes` names a feature's passes: on native Vulkan the probe then measures their **GPU time**
  (`FrameTimeProbeMode.GpuTime`, labelled "GPU time"); elsewhere the frame time delta as before
  ([Measuring what a feature costs](guides/rendering-performance.md#measuring-what-a-feature-costs)).
- **`MeshletRendering.BuildWhileOff`** (M23b B6): builds meshlets at load while `Mode` is off, so `Mode` can switch
  already loaded meshes at run time.
- **Shader interface v2 for your own shaders** (M23b B5c): a shader file whose `#version` is 460 declares its
  parameters with `YETI_UNIFORM(type, name)`, `YETI_UNIFORM_ARRAY(type, name, count)` and `YETI_TEXTURE(name)`, and
  writes an own vertex shader's clip position through `yetiClip(...)`. Nothing changes on the C# side: the same
  `Shaders.Load` and `LoadSurface`, uniform names and texture units. It compiles natively on the native Vulkan
  backend, and as GLSL 330 on SDL3 and raylib. See [Migrating your shaders](guides/shader-migration.md).

### Removed

- **The native backend's older drawing path** (the "v1 shim", M23b B5c part 2). Every engine shader and every user
  shader it can translate already drew through the new path, with the same pixels, so nothing changes for them. A GLSL
  330 user shader it can't translate (sampler arrays, samplers other than `sampler2D`, uniform blocks, unusual uniform
  types) now fails to load on native Vulkan, with an error naming the shader and
  [Migrating your shaders](guides/shader-migration.md); draws that use it are skipped, and it still works on SDL3 and
  raylib.
- **The debug switches `YETI_DEBUG_NO_V2`, `YETI_DEBUG_NO_V2_MESH`, `_TERRAIN`, `_SKY`, `_POST`, `_2D`, `_FOG`,
  `_FOLIAGE`, `_PARTICLES`, `_CLUSTERS`, `_DECALS`, `_IMPOSTORS`, `_EDITOR` and `YETI_DEBUG_SHIM_USERS`**: they kept
  shaders on, or reported shaders on, the older path, which is gone.

### Deprecated

- **GLSL 330 custom shaders** (surface shaders, their own `.vert`, screen shaders and post effects; D-077 Q5). They
  keep working on every backend, and are removed no earlier than M24. Loading one logs a warning once per file that
  names [Migrating your shaders](guides/shader-migration.md), which has the before and after of each kind. On the
  native backend they now draw through the same path as the engine's shaders (rewritten into that form when they
  load), with the same pixels; one that can't be rewritten fails there (see Removed above).

## Unreleased (M23a)

### Added

- **The native Vulkan backend** (`Yeti.Backend.Vulkan`, opt-in): `WindowConfig.Backend = VulkanBackend.Create()`, or
  `--backend vulkan` on the samples and `YetiEditor`. Yeti's own Vulkan 1.3 device on SDL3's window, with a render
  graph that derives barriers, a bindless resource heap and GPU timestamps for every pass. It needs Vulkan 1.3 with
  descriptor indexing, buffer device addresses and `drawIndirectCount`; below that, or without a Vulkan driver, it logs
  why and runs SDL3's device instead. Windows and Linux only. See
  [Choosing a backend](guides/backends.md#the-native-vulkan-backend).
- **`WindowConfig` settings for the native backend** (other backends ignore them): `GpuTimestampsPerFrame` (default
  512), `GpuHeapTextures` (16,384), `GpuHeapSamplers` (256) and `GpuHeapBuffers` (4,096), with the `DefaultGpuHeap*`
  constants.
- **GPU-driven meshlets** (native Vulkan with mesh shaders): `MeshletRendering` with `MeshletRenderingMode`, opt-in
  (`Mode` defaults to `Off`, because without Hi-Z occlusion they measured slower on dense scenes), and the
  `RenderStats` counters `MeshletDraws`, `MeshletsSubmitted`, `MeshletsFrustumCulled` and `MeshletsConeCulled`. See
  [Large scenes](guides/large-scenes.md#gpu-driven-meshlets-native-vulkan).
- **Meshlets at import:** `Yeti.Import.Meshlets.MeshletProcessor` and `MeshletOptions` add a meshlet stream to `.glb`
  models (the `YETI_meshlets` glTF extension, used but not required), built with meshoptimizer v1.3. `yeti-import`, and
  so the publish step, runs it by default (`--no-meshlets` turns it off), and the FBX processor's GLB carries the stream
  (`FbxProcessor.Version` 2). See [Textures and import](guides/textures-and-import.md#models-meshlets).
- **Debug switches** for the native backend: `YETI_GPU`, `YETI_VK_SYNC_VALIDATION`, `YETI_DEBUG_FRAME_GRAPH`,
  `YETI_DEBUG_NO_FRAME_GRAPH`, `YETI_DEBUG_NO_V2*` (removed again in M23b), `YETI_DEBUG_NO_MESHLETS` and
  `YETI_DEBUG_MESHLET_STATS` ([Debug switches](guides/backends.md#debug-switches)).

### Removed public API

- **`WindowConfig.Msaa`** (obsolete since M20). Use `WindowConfig.MsaaSamples`: `Msaa = true` was `MsaaSamples = 4`, and `false` was `0`.
- **`Yeti.Client.Input.RaylibInputPlugin`** (obsolete since M20). `ClientPlugin` now adds `InputBackendPlugin` on every backend, raylib included, so `app.HasPlugin<RaylibInputPlugin>()` becomes `app.HasPlugin<InputBackendPlugin>()`. Games that add the input plugin themselves use `new InputBackendPlugin()`, with the same `ReadTouch` setting.

### Deprecated

- **`PostProcess.Ssao` and the `Ssao` struct** are `[Obsolete]`. Use `PostProcess.AmbientOcclusion` with `Method = AmbientOcclusionMethod.Ssao`, which runs the same SSAO. Set `Radius` explicitly to keep a tuned look, because the old default was 0.5 m and the new one is 0.6 m; the other defaults are the same. The field still works, so scenes that save it keep loading and rendering, but it runs only while `AmbientOcclusion` is off. The default blur sharpness is now `AmbientOcclusion.DefaultBlurSharpness` (`Ssao.DefaultBlurSharpness` equals it).
- **The pre-cascade shadow uniforms** `lightVP`, `shadowTexel`, `shadowDepthBias` and `shadowNormalBias` in custom surface shaders. No built-in shader reads them. They are still set for now, and go away with the next shader interface. Use the cascade uniforms (`cascadeVP`, `cascadeRect`, `cascadeBias`, ...) or `yeti_lighting.glsl`'s `yetiDirectionalShadow`.

### Behaviour changes

- **None for games that don't opt in.** The default backend is unchanged (raylib when `WindowConfig.Backend` is left
  out), and SDL3 renders as before: on SDL3 and raylib the renderer now runs each frame through a render graph, but the
  commands those devices receive are unchanged (the graph adds no debug labels or timestamps there unless the
  `YETI_DEBUG_FRAME_GRAPH` report is on) and the goldens are identical. Meshlets are off unless you turn them on.
- Imported `.glb` models now carry a meshlet stream (a glTF extension other readers skip), so published `.glb` files
  are a little larger. `yeti-import --no-meshlets` leaves them as they are.
- On raylib, the input plugin `ClientPlugin` adds is now `InputBackendPlugin` itself rather than its `RaylibInputPlugin` subclass. Input behaves the same.
- GPU skinning keeps last frame's bone texture (for motion vectors) only where TAA or SSR can run, instead of on every device with compute. Rendering is unchanged.

### Documentation

- `WindowConfig.MsaaSamples`: SDL3 supports 2, 4 and 8 samples; only raylib turns any positive value into 4x.
- The texture-unit notes now match the engine's table: the built-in lit shader reads its PBR maps on units 1–5, and a custom program gets 5–8.
- Public API docs no longer carry internal milestone and step labels.
