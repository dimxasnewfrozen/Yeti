# Choosing a backend

Yeti draws, reads input and opens its window through a **client backend**. Your game code is the same on each one: the
renderers, UI, editor, audio and input actions all go through Yeti's own layer (D-073), so picking a backend is one
setting, not a port. There are three:

| | **Native Vulkan** (default on Windows and Linux, M23) | **SDL3** (default on macOS, M20) | **raylib** (on request; frozen) |
|---|---|---|---|
| Window and input | SDL3 | SDL3 | raylib (GLFW) |
| Graphics | Yeti's own Vulkan 1.3 device: bindless resources, a render graph, GPU timestamps ([below](#the-native-vulkan-backend)) | SDL's GPU API on **Vulkan**; **Metal** on macOS ([experimental](#macos-experimental)) | OpenGL 3.3 |
| Platforms | Windows and Linux (x64), on a GPU that meets the [baseline](#requirements-and-fallback); otherwise it runs SDL3's device | Windows and Linux, with a Vulkan driver; macOS 12+, experimental | Windows, Linux (also a browser and mobile path) |
| Shaders | yours in [their native form](#shaders-on-native-vulkan) (GLSL 330 is deprecated, [shader interface v2](shader-migration.md) compiles directly); the engine's own shaders are GLSL 460 | your GLSL 330 or shader interface v2 file as GLSL 330, compiled to SPIR-V by Yeti (and translated to MSL on macOS; cached) | GLSL 330 (or shader interface v2 as GLSL 330), compiled by the driver |
| Audio, image and font decoding | raylib, as on SDL3 | raylib (the same code, so it sounds and decodes the same) | raylib |
| GPU timings in the profiler | yes, and per render-graph pass | "GPU n/a" (SDL3 has no timestamp queries; use the [frame-time probe](rendering-and-shadows.md#measuring-what-a-feature-costs)) | yes |
| Model formats | glTF/GLB, OBJ | glTF/GLB, OBJ | glTF/GLB, OBJ, IQM, VOX, M3D |
| Compute, storage buffers, indirect draws (M22) | yes: the same features as SDL3 | yes: clustered lighting, TAA, SSR, volumetric fog, GPU particles and foliage | no |
| Meshlets with mesh shaders (M23) | yes, opt-in, on GPUs with mesh shaders ([Large scenes](large-scenes.md#gpu-driven-meshlets-native-vulkan)) | no | no |

**Which one?** Leave `WindowConfig.Backend` out and Yeti picks for you (since M23b), before the window opens, the first
of these the machine can run ([The default's fallback chain](#the-defaults-fallback-chain)): **native Vulkan** on
Windows and Linux; **SDL3** on a GPU below native's [baseline](#requirements-and-fallback), and on macOS (Metal);
**raylib** (OpenGL 3.3) on a machine with no Vulkan driver at all. Native Vulkan and SDL3 both run the [advanced visuals](#advanced-visuals-need-sdl3) (clustered lighting, TAA and SSR, volumetric fog,
GPU particles and foliage) and SDL's input and window handling (gamepads, IME placement, high-DPI rules); native
Vulkan adds real GPU timings and meshlets, and is at least as fast as SDL3 ([Status](#status-and-performance)). Pick
SDL3 yourself to stay on SDL's GPU API everywhere, or **raylib** (OpenGL 3.3, [frozen](#the-frozen-raylib-backend)) for
machines without Vulkan or for its browser and mobile path. All three draw the same picture to the eye; side by side,
the differences are in anti-aliased edges, 1-pixel lines and small shading details (see
[Known differences](#known-differences)).

## The default's fallback chain

With `WindowConfig.Backend` left out, `ClientPlugin` probes the machine once per process, before any window opens, and
takes the first backend that can run:

1. **Native Vulkan** (Windows and Linux): the Vulkan loader loads, an instance starts, and a GPU meets the native
   [baseline](#requirements-and-fallback). The probe creates no device and no window.
2. **SDL3** (SDL_gpu on Vulkan; Metal on macOS): SDL's own check says it can create its device. Asked only below the
   native baseline, and on macOS.
3. **raylib** (OpenGL 3.3, [frozen](#the-frozen-raylib-backend)): no Vulkan driver at all, as on some VMs, remote desktop
   sessions, old integrated GPUs and CI machines with only software OpenGL (Mesa llvmpipe); or no Metal device.

The log says which and why in one line at startup, a warning when it had to fall back to raylib:

```text
info: Yeti.Client.ClientPlugin[0] Vulkan GPU meets the native baseline (NVIDIA GeForce RTX 4060 Laptop GPU, the best discrete GPU that meets the baseline): using vulkan (native Vulkan 1.3)
warn: Yeti.Client.ClientPlugin[0] No Vulkan driver (vkCreateInstance failed: ErrorIncompatibleDriver (no usable Vulkan driver)): using raylib (OpenGL 3.3)
```

The probes are the gate. If native Vulkan's device still fails on the window after its probe passed, it runs SDL3's
device on the same window ([Requirements and fallback](#requirements-and-fallback)); if SDL3's device fails after its
probe passed, the game stops with SDL's error, because raylib needs a window of its own. `ClientBackends.Default` names
the choice, which is what a settings menu shows as the game's default.

**A backend that was chosen is never switched.** `Backend = Sdl3Backend.Create()` in code, or a sample's `--backend
sdl3`, fails loudly where it can't run. A backend the player picked in the settings menu goes through the settings'
[crash-loop guard](settings-and-rebinding.md#choosing-the-backend): if it never presents a frame, the next launch
starts on the default chain and clears the setting.

## Trying the backends on the samples

Every sample client, and `YetiEditor`, runs on the engine's default without a flag and takes
`--backend vulkan|sdl3|raylib` to pick one:

```sh
cd samples/Sandbox3D.Client && dotnet run                                  # the default: native Vulkan (SDL3 on macOS)
cd samples/Sandbox3D.Client && dotnet run -- --backend sdl3
cd samples/Sandbox3D.Client && dotnet run -- --backend raylib             # OpenGL 3.3
cd samples/Forest/Forest.Client && dotnet run -- --backend sdl3 --editor   # the in-game editor on SDL3
dotnet run --project src/Yeti.EditorApp -- --backend raylib               # YetiEditor's own window on raylib
dotnet run --project samples/Showcase                                     # the M22 showcase on the default backend
dotnet run --project samples/Showcase -- --backend sdl3                   # the showcase on SDL3
```

## Advanced visuals need SDL3

M22 added features that need compute shaders, storage buffers and indirect draws. SDL's GPU API has them; OpenGL 3.3
doesn't (and macOS caps OpenGL at 4.1, which doesn't either). So the work is split by what each feature needs (D-076).
The [native Vulkan backend](#the-native-vulkan-backend) runs everything in the SDL3 column too:

| Runs on both backends | SDL3 only (Vulkan; Metal experimental) | On raylib instead |
|---|---|---|
| PBR materials, image-based lighting, reflection probes | Clustered lighting (about a thousand lights) | the per-camera light limits |
| GTAO and SSAO | Temporal anti-aliasing | no anti-aliasing on post-processed cameras |
| Auto-exposure (on SDL3 with a compute histogram from the High tier) | Screen-space reflections | the probes' and the sky's reflections |
| AgX and fitted ACES tone mapping, energy-conserving bloom, lens dirt | Volumetric fog and god rays | distance fog |
| Depth of field | GPU particles | the CPU simulation |
| The frame-time probe | GPU foliage with Hi-Z culling | CPU placement and culling |

A game doesn't branch on the backend: each SDL3-only feature has an `Auto` mode that uses the GPU where it can and
**quietly** keeps the older path elsewhere, and an `On`/`Gpu` mode that logs **one warning** where it can't. Nothing
throws. On Metal, volumetric fog also needs 3D storage writes, which some older Mac GPUs lack; it falls back to distance
fog there. The full table, with the caps each feature checks, is in
[GPU particles and foliage](gpu-effects.md#what-runs-where). The Showcase sample shows all of it, and takes
`--backend raylib` to compare.

## Picking SDL3 (or raylib) yourself

`Yeti.Client` brings the default backends with it, so a game that leaves the backend out needs nothing else. To name
one in code:

1. Reference the backend package next to `Yeti.Client`. Naming the backend's type needs a **direct** reference:

   ```xml
   <PackageReference Include="Yeti.Backend.Sdl3" Version="..." />
   ```

   In a game made from the templates, add `<YetiReference Include="Yeti.Backend.Sdl3" />` to the client project
   instead (the `yeti-3d` template has the line for raylib, commented out). For raylib the package is
   `Yeti.Backend.Raylib` and the factory `RaylibBackend.Create()`.

2. Set `WindowConfig.Backend`:

   ```csharp
   using Yeti.Backend.Sdl3;

   app.AddPlugin(new ClientPlugin(new WindowConfig
   {
       Width = 1280,
       Height = 720,
       Backend = Sdl3Backend.Create(), // leave it out (null) for the default: native Vulkan, else SDL3, else raylib
   }));
   ```

That's all: nothing else in the game changes. A game can also choose at startup, as the samples do with their flag:
`Backend = useSdl3 ? Sdl3Backend.Create() : null`. To let players choose in the settings menu, add
`GraphicsSettingsPlugin`: Yeti's three backends are registered by default ([Settings](settings-and-rebinding.md#choosing-the-backend)).

**What the player's machine needs:**

- **A Vulkan driver.** Every current GPU driver on Windows and Linux has one. Without it, a game that **names** SDL3
  (or native Vulkan) can't get a GPU device and stops with an error that says so: Yeti never switches a backend the game
  or the player chose. The **default** backend has no such need: without Vulkan it runs on raylib
  ([The default's fallback chain](#the-defaults-fallback-chain)).
- **raylib's native library** still ships with the game, because audio and image and font decoding stay on raylib's
  CPU code (D-074). It opens no raylib window. On **Linux**, `libraylib.so` needs `libX11.so.6`: every desktop
  distribution has it, Wayland sessions included (through the XWayland libraries), but a Wayland-only system without
  libX11 can't load it.

**Validation layers (developers).** Debug builds ask SDL for Vulkan's validation layers, which report misuse of the
GPU API in the log. They are used when installed: on Windows, install the LunarG Vulkan SDK; on Linux, the
`vulkan-validationlayers` package. Without them the log says so once, and everything else works.

## Shaders on SDL3

Your shaders (surface shaders, post effects, custom passes; GLSL 330 or [shader interface v2](shader-migration.md)) work unchanged: Yeti compiles them to SPIR-V
with glslang, using Vulkan's relaxed rules for GLSL, and keeps OpenGL's conventions, so `gl_FragCoord`,
`gl_FrontFacing`, texture coordinates and depth values mean what they mean on raylib. A few rules are specific to
SDL3:

- **Each stage reads at most 4 KB of uniforms.** A program's loose uniforms (both stages share one block) can be
  larger, but the vertex stage and the fragment stage may each read only the first 4,096 bytes of it: SDL 3.4 binds
  that much of the uniform buffer per draw (`MAX_UBO_SECTION_SIZE`), and reading past it is undefined on Vulkan. A
  shader that reads more fails to compile with a message that says so. The built-in lit shader fits at every
  `Lighting` setting the engine accepts (its light arrays are capped at `Lighting.LightUniformBudget`, about 3.5 KB in
  all); the limit matters for your own large uniform arrays, which can move into a texture instead.
- **Sampler arrays are split.** `uniform sampler2D faces[6];` becomes six samplers on consecutive texture units, and
  each use must have a **constant index** (`faces[3]`; a loop variable is not constant, so write the
  index as a number). A variable index is a compile error with a clear message.
- **At most 16 samplers per stage,** counting texture units: samplers that share a unit share a slot.
- **`gl_InstanceID` and `gl_VertexID`** behave as on OpenGL: `gl_InstanceID` starts at 0 for each draw, even for
  instanced draws that start at a later instance.
- **Compile errors** point at your file and line, as on raylib (Yeti adds `#line` directives after the code it
  injects).

**The shader cache.** Compiling to SPIR-V takes a few milliseconds per program, so compiled shaders are cached:

- The engine's own default programs ship precompiled inside `Yeti.Backend.Sdl3` (the **seed**), so a game's first
  launch doesn't compile them. Programs the seed doesn't cover (your shaders, non-default light limits, the editor's
  shaders) compile the first time they are used.
- Everything compiled is kept in a per-user **disk cache**, so later runs start warm. It lives in
  `<local app data>/Yeti/<app name>/shader-cache` by default. Set `WindowConfig.ShaderCacheDirectory` to move it, or to
  `""` to turn it off (each run then compiles what the seed lacks). A stale or damaged entry is simply recompiled.

```csharp
new WindowConfig
{
    Backend = Sdl3Backend.Create(),
    ShaderCacheDirectory = Path.Combine(AppContext.BaseDirectory, "shader-cache"), // next to the game instead
}
```

Hot reload works as on raylib: save the file and it recompiles.

## The native Vulkan backend

`Yeti.Backend.Vulkan` (M23, D-077) is Yeti's own Vulkan device on SDL3's window and input. Where SDL3 runs Yeti's
renderer through SDL's portable GPU API, the native backend talks to Vulkan directly, with a device contract made for
modern GPUs:

- **A render graph.** Each frame is recorded as passes that declare what they read and write. The graph derives the
  barriers between them (synchronization2), folds clears into the next pass, drops passes nobody reads and reuses
  transient textures across frames.
- **Bindless resources.** One global descriptor heap holds every texture, sampler and storage buffer, and each 2D
  texture with its sampler as one combined slot; the engine's shaders index it, so a draw binds no textures. Each
  draw's values are one record in the frame's ring buffer, which the shaders read as a uniform block (M23b).
- **Real GPU timings.** Every graph pass is timed with GPU timestamps, and the profiler shows GPU times as it does on
  raylib ([Measuring what a feature costs](rendering-and-shadows.md#measuring-what-a-feature-costs)).
- **Mesh shaders**, where the GPU has them, for [GPU-driven meshlets](large-scenes.md#gpu-driven-meshlets-native-vulkan)
  (opt-in).

Every engine shader runs as a GLSL 460 program on the heap there, and since M23b so do your own shaders: each gets a
native form when it loads ([Shaders on native Vulkan](#shaders-on-native-vulkan)). The picture is SDL3's: see
[Known differences](#known-differences).

### Choosing it

It is the default on Windows and Linux: leave `WindowConfig.Backend` out. To name it in code (say, to pick it from
your own launcher), reference `Yeti.Backend.Vulkan` (in a game made from the templates,
`<YetiReference Include="Yeti.Backend.Vulkan" />`) and set the backend:

```csharp
using Yeti.Backend.Vulkan;

app.AddPlugin(new ClientPlugin(new WindowConfig
{
    Width = 1280,
    Height = 720,
    Backend = VulkanBackend.Create(), // native Vulkan; falls back to SDL3's device below the baseline
}));
```

The samples and `YetiEditor` take `--backend vulkan`. The settings menu offers it whenever `GraphicsSettingsPlugin` is
added (Yeti's backends are registered by default). The menu shows it as
"Vulkan (native)" and the SDL3 backend as "Vulkan (SDL3)"; the `settings.backend.vulkan` localization key overrides
the name ([Settings](settings-and-rebinding.md#choosing-the-backend)).

### Requirements and fallback

The native backend needs a GPU and driver with:

- **Vulkan 1.3** (dynamic rendering, synchronization2, timeline semaphores, maintenance4);
- **descriptor indexing** for the bindless heap, including update-after-bind, `descriptorBindingUpdateUnusedWhilePending`
  and non-uniform indexing of storage buffers;
- **buffer device addresses**;
- **`drawIndirectCount`**;
- **`uniformBufferStandardLayout`** (since M23b; every Vulkan 1.3 driver has it).

Roughly: NVIDIA Turing (GTX 16xx, RTX 20xx) and newer, AMD RDNA1 and newer, Intel Xe and newer, with a current driver;
Mesa's lavapipe also qualifies. The Vulkan loader comes with the GPU driver and isn't shipped with the game.

**Below the baseline, the game still runs.** As the default, it isn't even tried there: the default's probe picks SDL3,
or raylib without any Vulkan driver ([The default's fallback chain](#the-defaults-fallback-chain)). Named in code
(`VulkanBackend.Create()`), or when its device fails on the window although the probe passed, it logs one line saying
why ("Native Vulkan is not supported here (...); the vulkan backend falls back to SDL3's SDL_gpu device.") and uses
SDL3's device on the same window, so the player gets the SDL3 backend; without any Vulkan driver SDL3's device can't
start either, and the game stops with SDL's error. A device that fails to start for another reason falls back the
same way, logged as an error. At startup the log names the device, why it was chosen, its capabilities and whether
validation is on ("Native Vulkan device: ...").

**Platforms:** Windows and Linux, x64. macOS has no native Vulkan path (MoltenVK lacks mesh shaders and ray tracing);
it stays on SDL3 with Metal (the default doesn't probe native there). `VulkanBackend.Create()` finds no Vulkan loader
there and falls back to SDL3 like any machine below the baseline (not yet tried on a Mac).

### Status and performance

Native Vulkan is the **default on Windows and Linux** since M23b (D-077): leaving `WindowConfig.Backend` out gives it,
and SDL3 on macOS. It became the default once it measured at least on par with SDL3 (interleaved runs on an RTX 4060
laptop, the samples' 1280×720 window at the display's scale, v-sync off; medians with the range):

| Scene | Drawn at | Native Vulkan | SDL3 |
|---|---|---|---|
| Forest overview | 1600×900 | **1.55 ms** (1.55–1.67, 5 runs) | 1.61 ms (1.52–1.65, 5 runs) |
| Forest overview | 1920×1080 | **2.52 ms** (2.48–2.77, 4 runs) | 2.73 ms (2.68–2.80, 4 runs) |
| Showcase meadow (meshlets off, the default) | 1600×900 | **11.84 ms** (11.55–12.99, 11 runs) | 12.25 ms (11.21–12.81, 11 runs) |
| Showcase meadow | 1920×1080 | **15.85 ms** (14.49–15.86, 3 runs) | 16.16 ms (14.48–16.47, 3 runs) |

The laptop GPU these ran on throttles, so single runs vary by several percent; the medians are what count. At M23a the
native backend was about 16 % slower on Forest: the engine shaders on the bindless heap read their per-draw values from
storage buffers in the fragment stage. M23b reads them as uniform data, samples through combined image-sampler slots
and fetches shadow-map taps directly, which took the sum of Forest's GPU pass times from about 1.63 to about 1.3 ms at
1600×900, and from 1.95 to 1.66 ms at 1920×1080 (`YETI_DEBUG_GPU_PASSES`). With the Showcase's GPU meshlets turned on (`--meshlets on`) the meadow is still slower
natively, as at M23a; meshlets stay opt-in until Hi-Z occlusion lands (M23b B0).

### Capabilities

Internally the renderer works against one contract with two **tiers**. The native backend is the full tier; SDL3 and
raylib run the portable tier through an adapter, so they keep their M22 behaviour unchanged:

| | **Full tier** (native Vulkan) | **Portable tier** (SDL3, raylib) |
|---|---|---|
| Synchronization | barriers derived by the render graph | the device orders its own work |
| Resource binding | one bindless heap (see the settings below) | texture units per draw (the [unit table](rendering-and-shadows.md#texture-units)) |
| GPU timestamps | every graph pass, plus the profiler's passes | raylib: the profiler's passes; SDL3: none |
| Depth | reverse-Z; perspective cameras with an infinite far plane (`yetiDepth` decodes it) | standard, clipped at `Camera3D.Far` |
| Shaders | GLSL 460 / SPIR-V 1.6 for every engine shader (since M23b also GPU foliage, GPU particles, volumetric fog, light clusters, decals, impostors and the editor's), and since M23b B5c for your own shaders too (their native form) | GLSL 330 (450 for compute) |
| M22 advanced visuals | yes | SDL3 yes; raylib keeps the older paths |
| Meshlets | with mesh shaders, opt-in | no |

Beyond the baseline, the native backend detects optional GPU features and reports them in the startup log:

| GPU feature | Used for | In M23a |
|---|---|---|
| Mesh and task shaders (`VK_EXT_mesh_shader`) | meshlets | used, when `MeshletRendering` is turned on |
| Ray queries, acceleration structures, ray-tracing pipelines | ray-traced shadows, AO, reflections and GI ([Ray tracing](ray-tracing.md)) | reported only; the raster versions run |
| Variable-rate shading (`VK_KHR_fragment_shading_rate`) | coarser shading where detail doesn't show ([Variable-rate shading](rendering-and-shadows.md#variable-rate-shading)) | used from M23b, when `VariableRateShading` is turned on |

Features without the GPU support (or on SDL3 and raylib) keep their existing paths, as the M22 features do.

### Settings

Every limit is a `WindowConfig` setting with a default. Other backends ignore them.

| Setting | Default | What |
|---|---|---|
| `GpuTimestampsPerFrame` | 512 | GPU timestamps one frame may record: two per timed pass, so 512 times 256 passes. Past it, later passes go untimed (logged once). Raise it if a large frame logs that |
| `GpuHeapTextures` | 16,384 | textures in the bindless heap (render targets and fonts count). Past it the backend warns once and further textures read as white in engine shaders. The GPU's own limit caps it |
| `GpuHeapSamplers` | 256 | samplers in the heap: one per distinct filter and wrap combination |
| `GpuHeapBuffers` | 4,096 | storage buffers in the heap: per-draw data, lights, particle and foliage state |

```csharp
new WindowConfig
{
    Backend = VulkanBackend.Create(),
    GpuTimestampsPerFrame = 1024,  // a frame with more than 256 timed passes
    GpuHeapTextures = 32768,       // a very large open world
}
```

The backend also keeps a pipeline cache next to the shader cache (`vulkan-pipelines.bin` in
`WindowConfig.ShaderCacheDirectory`), so later runs create pipelines faster. A cache written by another GPU or driver
is ignored.

### Shaders on native Vulkan

Your shaders (surface shaders, their own vertex and shadow variants, post effects, custom passes) keep working, and
since M23b B5c each one gets a native form when it loads: its uniforms become members of the draw's record, its
textures slots of the bindless heap, and it draws through the same path as the engine's shaders, with the same pixels
as before. A shader written for [shader interface v2](shader-migration.md) (`#version 460`, `YETI_UNIFORM`,
`YETI_TEXTURE`) compiles that way directly. A GLSL 330 shader is rewritten into that form first. A shader the native
form can't hold (a sampler array, a `samplerCube`, a uniform block) fails to load on native Vulkan, with an error naming
it and the migration guide (since M23b B5c the native backend has no older path to draw it with).

Two conventions differ underneath: the native backend draws the window like an off-screen target (top row first) and
stores depth reversed (reverse-Z). Your shaders still see standard depth and GL's conventions as long as they use
`yeti_platform.glsl`'s helpers: `yetiFragCoord()` rather than raw `gl_FragCoord`, and `yetiDepth(d)` for a value read
from a depth texture ([Custom surface shaders](rendering-and-shadows.md#custom-surface-shaders)). On raylib and SDL3
the helpers are exactly the raw values, so using them costs nothing.

**Depth on the native backend (M23b B5c).** A perspective camera there draws with an **infinite far plane**: its depth
stores `near / distance`, so geometry beyond `Camera3D.Far` is never clipped, and `Far` is the draw distance instead
(culling, shadow cascades, light clusters, the fog volume). Shadow maps and orthographic cameras keep a finite far plane.
`yetiDepth(d)` returns the standard depth of the projection the depth was drawn with: near 0, far 1, where for a
perspective camera on native Vulkan "far" is infinity, so `yetiDepth(d)` is `1 - near / distance` and exactly 1 on
the sky. To turn it into a view position or distance, use the projection the renderer gives your shader (for example
`RenderPass.Projection`, which is always the one the GPU drew with) and unproject:

```glsl
vec4 p = invProjection * vec4(ndc, yetiDepth(d) * 2.0 - 1.0, 1.0);
vec3 view = p.xyz / max(p.w, 1e-7); // w is 1 / distance: 0 on the sky with an infinite far plane
```

That works on every backend. Test `yetiDepth(d) >= 1.0` for the sky first. A linearization written with the camera's
far distance (`near * far / (far - d * (far - near))`) is wrong on native Vulkan: there the distance is
`near / (1.0 - yetiDepth(d))`.

**GLSL 330 custom shaders are deprecated since M23b** and are removed no earlier than M24 (D-077). They still work on
every backend. Loading one logs a warning once, and [Migrating your shaders](shader-migration.md) shows the changes.

### Debug switches

Environment variables for checking and comparing; none is a game setting.

| Variable | What it does |
|---|---|
| `YETI_GPU=<index or name>` | picks the GPU: an index into Vulkan's device list, or part of a device's name (it must meet the baseline). By default a discrete GPU is chosen first |
| `YETI_VK_SYNC_VALIDATION=1` | adds synchronization validation to the validation layers (slow; CI turns it on) |
| `YETI_DEBUG_FRAME_GRAPH=N` | at the N-th frame, logs the frame's render graph (passes, barriers) and the GPU time of each pass (on OpenGL and SDL3 the graph labels and times its passes only while this is set) |
| `YETI_DEBUG_GPU_PASSES=N` | after 120 frames, collects N frames' GPU times and logs each render-graph pass's median (with p10 and p90), their total and the frame's span (M23b) |
| `YETI_DEBUG_NO_FRAME_GRAPH=1` | records the frame straight to the device, without the render graph (A/B comparisons) |
| `YETI_DEBUG_NO_MESHLETS=1` | draws every mesh through the classic path |
| `YETI_DEBUG_MESHLET_STATS=1` | counts culled meshlets on the CPU into `RenderStats` (with `YETI_DEBUG_FRAME_GRAPH=N`, also logged) |

The samples' `--device-selftest` runs the native device's own self-test before the usual one and logs PASS or FAIL.

Since M23b the native backend has no older drawing path, so the `YETI_DEBUG_NO_V2*` switches (which kept engine shaders
on it) and `YETI_DEBUG_SHIM_USERS` are gone. A user shader with no native form fails to load there, with an error that
names it ([Migrating your shaders](shader-migration.md)); any other program without one is reported once, and its draws
are skipped.

### Validation

Debug builds turn on Khronos's validation layer when it is installed, and route its messages to the app log as
`Vulkan Validation: ...` errors and warnings. On Windows, install the LunarG Vulkan SDK; on Linux, the
`vulkan-validationlayers` package. Without them the log says so once and everything else works. Add
`YETI_VK_SYNC_VALIDATION=1` to also check synchronization (missing or wrong barriers). CI runs the native backend on
lavapipe with both, and fails on any validation message from it.

### Packaging

`Yeti.Backend.Vulkan` brings Vortice.Vulkan (managed only) and VMA's small native library, and references
`Yeti.Backend.Sdl3`, so a game with it also has the SDL3 backend. Since M23b `Yeti.Client` references both (they are
its default backends), so every game has them, and raylib's. Its `buildTransitive` target keeps only the
**win-x64** and **linux-x64** VMA natives in `bin/`; `YetiVulkanPruneNatives` (`false` keeps all) and
`YetiVulkanNativeRids` override it, as for [SDL3](#packaging-and-rids). A game built against the engine's source imports
`src/Yeti.Backend.Vulkan/buildTransitive/Yeti.Backend.Vulkan.targets` by hand, next to SDL3's.

## The frozen raylib backend

Since M23 the raylib backend (OpenGL 3.3) is **frozen** (D-077). It keeps working and keeps every M22 path it has, but
it gets no new features, and since M23b it runs only when a game or player asks for it (`RaylibBackend.Create()`,
`--backend raylib`, or the settings menu's "OpenGL"). New rendering features are built for the native
backend and fall back to the M22 behaviour on raylib and SDL3, as the M22 features already do on raylib.

## Packaging and RIDs

`Yeti.Backend.Sdl3` brings SDL3, glslang and SPIRV-Cross as native libraries. Its packages ship natives for many
platforms (Android, macOS, ARM), which an ordinary `dotnet build` or `dotnet run` would copy into `bin/` for every one
of them: about 200 MB. So the package carries a build target (`buildTransitive`) that keeps only the **win-x64**,
**linux-x64** and **macOS** (`osx-arm64`, `osx-x64`, and SPIRV-Cross's universal `osx`) natives, the platforms the
backend supports, and the one `libSDL3.so`/`libSDL3.dylib` SDL3 loads (the macOS natives add about 33 MB to `bin/`). It prunes only the SDL3
backend's own packages (SDL3, glslang, SPIRV-Cross): raylib's natives belong to the raylib backend, which the same game
may run on, so they stay for every platform raylib supports (macOS and win-x86 included). Two properties override it
in your project:

| Property | Default | What |
|---|---|---|
| `YetiSdl3PruneNatives` | `true` | `false` keeps every native the packages ship |
| `YetiSdl3NativeRids` | `win-x64;linux-x64;osx-arm64;osx-x64;osx` | the RIDs to keep, separated by `;` (drop the `osx` ones if you never run on a Mac) |

A RID-specific publish (`publish.cmd`/`publish.sh`, `YetiPublish`, or `dotnet publish -r linux-x64`) copies only that
RID's natives anyway. What SDL3 adds to a published game: about **14 MB on win-x64** (SDL3, glslang, SPIRV-Cross,
SharpGLTF) and about **29 MB on linux-x64**, on top of raylib's library, which stays.

**Referencing the backend's project instead of its package** (a game built against the engine's source, as the
samples are): a project reference doesn't run the package's build target, so import it yourself, or `bin/` gets every
RID's natives:

```xml
<ProjectReference Include="path/to/src/Yeti.Backend.Sdl3/Yeti.Backend.Sdl3.csproj" />
<Import Project="path/to/src/Yeti.Backend.Sdl3/buildTransitive/Yeti.Backend.Sdl3.targets" />
```

Dedicated servers never reference a client backend; `tools/check-headless.ps1` checks that for the samples.

## macOS (experimental)

Since M21 the SDL3 backend runs on macOS through SDL's **Metal** driver. It is **experimental**: CI builds it and
checks its shaders, but **nobody has seen it render yet**, because the team has no Mac. Treat it as a preview until
the checks below have been done on a real Mac. (The raylib backend also runs on macOS, on Apple's deprecated
OpenGL 4.1, best effort: no BC7 in hardware there, so BC7 textures decode on the CPU.)

**How it works.** On macOS the backend asks SDL for the `metal` driver. Your GLSL is compiled to SPIR-V exactly as on
Vulkan, then **SPIRV-Cross translates it to Metal Shading Language** (MSL 2.1 for macOS), and SDL compiles the MSL
when it creates the shader. Nothing changes in your shaders:

- **Bindings** follow SDL's Metal rules: a stage's sampler slot *i* is `[[texture(i)]]` and `[[sampler(i)]]`, the
  uniform block is `[[buffer(0)]]`, and vertex inputs come through `[[stage_in]]`, so they never collide with the
  vertex buffers SDL binds from `[[buffer(14)]]`. Samplers that share a texture unit (the terrain's layer normals)
  become one Metal argument, because Metal arguments need distinct indices.
- **Conventions** are Vulkan's: SDL gives Metal the same normalized device coordinates (depth 0..1, Y up) and the same
  framebuffer and texture origins (top left) as Vulkan, so Yeti's flipped-framebuffer layout (D-074) carries over
  unchanged: `gl_FragCoord`, `gl_FrontFacing`, texture coordinates and depth mean what they mean on raylib.
- **Depth:** Apple silicon has no 24-bit depth, so `Depth24` targets are 32-bit float there, as on GPUs without D24
  elsewhere.
- **Compressed textures:** BC1/BC4/BC5/BC7 are used when Metal reports BC support (Apple silicon on macOS 11+ does);
  otherwise they decode on the CPU, as on any device without them.
- **The shader cache** keys entries by language as well, so a program's SPIR-V and MSL never mix. The precompiled seed
  stays SPIR-V: on a Mac, a seeded program is translated to MSL at load (about a millisecond per stage) and the MSL is
  cached on disk, so later runs read it directly. Metal compiles the MSL itself either way.
- **Metal API validation:** run with `MTL_DEBUG_LAYER=1` to have Metal check every call.

**What is verified (CI, the `macos` job on `macos-latest`):**

- The whole solution builds on macOS, the non-GUI tests pass, and the headless server runs.
- The macOS natives load: SDL3, glslang, SPIRV-Cross, and raylib's image and audio decoding.
- Every engine program (the 18 default programs and the device's clear programs) translates to MSL with SDL's binding
  indices, and **each MSL file compiles with Xcode's `metal`**. The same translation and index checks also run on
  Windows and Linux in the unit tests.
- The device self-test runs on Metal **when the runner can create a Metal device**. Hosted Mac runners are virtual
  machines, so it may be reported as skipped (with SDL's reason), and a failure there doesn't fail the build yet.

**What is not verified:** that anything renders correctly. No golden scene, sample or editor session has been seen on
Metal, and nothing has been run on a real Mac's GPU, Retina display or audio device.

**The human check on a real Mac (Apple silicon, macOS 12 or later):**

1. `cd samples/Sandbox3D.Client && MTL_DEBUG_LAYER=1 dotnet run -- --backend sdl3 --device-selftest` prints
   "Device self-test ... PASS" with "SDL3 Metal".
2. Run Sandbox3D, Platformer and Forest with `--backend sdl3`: the image is upright, front faces aren't culled,
   shadows, SSAO, fog, the sky and terrain look as on Windows, and Metal's validation reports nothing.
3. Capture the goldens with `tools/capture-goldens.ps1` and compare them with the Windows SDL3 captures within the
   cross-backend rule (`tools/compare-shots --tolerance`).
4. Check Retina scaling: a window at 2× density is sharp and UI hit-testing lines up with the cursor.
5. Check audio plays (it is raylib's, as on the other platforms) and gamepads work.

Packaging a Mac `.app`, code signing and notarization are covered separately (`Yeti.Build`), and are human checks on
a Mac too.

## Known differences

Yeti compares the samples' golden scenes on both backends on one machine with a cross-backend rule: at most 0.5 % of
pixels differ by more than 3 in a channel, the mean difference is at most 0.5, and no 8×8 block has more than a
quarter of its pixels over 3 (`tools/compare-shots --tolerance`). On the M20 reference machine (NVIDIA RTX 4060), 12 of
the 14 scenes meet it; 2D and the menus are pixel-identical. To get there, M20 made both backends do the same work
where they used to differ:

- **MSAA resolve.** The GL backend draws a multisampled window into its own back buffer and averages the samples as
  stored, as Vulkan does (NVIDIA's GL driver resolved the window's own buffer in linear light).
- **Lines** are drawn as one-pixel-wide triangles on both, because the two APIs rasterize line primitives by
  different rules.
- **Dithered fades** (LOD crossfades, occluder fades) compute their pattern in integers, so both compilers dither the
  same pixels.
- **SSAO** reads depth by texel instead of at texel edges, where the choice of texel depended on the last bit of
  rounding.

What still differs, and why:

- **Floating-point detail.** The SPIR-V compiler and the GL driver round and fuse operations differently, so shading
  differs by up to 3 levels across lit, fogged and post-processed surfaces. SSAO amplifies this a little at middle
  distances.
- **Rasterization ties.** SDL3 draws into a vertically flipped framebuffer (GL's layout, D-074), so where an edge passes
  exactly through a pixel centre the two APIs can break the tie differently, and thin foliage and impostor edges can
  flip single pixels. With MSAA on, no sample sits at a pixel centre and the text ties disappear; dense distant trees
  (Forest's overview) still exceed the rule's 8×8-block limit by a few blocks.
- **Depth format.** GPUs without 24-bit depth (some AMD cards) get 32-bit float depth on SDL3, which can move
  shadow-acne thresholds slightly.

Other limits on SDL3 today:

- The GPU profiler shows "GPU n/a": SDL's GPU API has no timestamp queries.
- IQM, VOX and M3D models don't load (glTF/GLB and OBJ do); they raise a clear error.
- The largest texture is assumed to be 8192×8192, because SDL can't report the real limit.
- Direct3D 12 isn't supported (SDL's D3D12 driver needs the closed-source `dxil.dll`). macOS runs on Metal, but is
  [experimental](#macos-experimental).
- Text input is always on (as raylib's character queue is), so on some platforms an input method's candidate window
  or an on-screen keyboard can appear while no text field has focus. The editor places the candidate window next to
  its focused field; turning text input off between fields is a later improvement.

**Native Vulkan against SDL3.** Both run the same shaders through the same compiler, so the difference is smaller than
SDL3's against raylib. The native backend draws the window top row first where SDL3 flips it, so the scenes drawn
straight to the window (2D, the UI, the editor) differ in MSAA edge samples and in half-pixel ties on mirrored rows. A
few shaders that read their loop bounds or constants from storage on native round one step differently (an fp16 step
in the IBL bake, 1 level on some blooming particles).

Other limits on native Vulkan today:

- Windows and Linux x64 only; macOS stays on SDL3.
- Ray tracing is used for shadows, ambient occlusion and reflections when a game turns it on ([Ray tracing](ray-tracing.md)); variable-rate shading when a game turns it on ([Variable-rate shading](rendering-and-shadows.md#variable-rate-shading)).
- Meshlets have no occlusion culling yet and are off by default ([Large scenes](large-scenes.md#gpu-driven-meshlets-native-vulkan)).
- `FrameTimeProbe` measures the GPU time of a feature's passes here (`GpuPassTimings`, M23b B6); on SDL3 and raylib it measures the frame time delta ([Measuring what a feature costs](rendering-and-shadows.md#measuring-what-a-feature-costs)).
- It is up to about 16 % slower than SDL3 on some scenes ([Status and performance](#status-and-performance)).
