# Choosing a backend

Yeti opens its window, reads input and draws through a **client backend**. Your game code is the same on each one. Most games never touch this: leave `WindowConfig.Backend` out and Yeti picks the best backend the machine can run. Read on if you want to name one yourself, support old machines, or write shaders.

| | **Native Vulkan** (default on Windows and Linux) | **SDL3** (default on macOS) | **raylib** (on request) |
|---|---|---|---|
| Graphics | Vulkan 1.3 | SDL's GPU API: Vulkan, or Metal on macOS ([experimental](#macos-experimental)) | OpenGL 3.3 |
| Platforms | Windows and Linux (x64), on a GPU that meets the [baseline](#requirements-and-fallback) | Windows and Linux with a Vulkan driver; macOS 12 or later | Windows and Linux (macOS best effort) |
| Rendering features | everything | everything but wind, contact shadows, cut-out anti-aliasing, ray tracing, variable-rate shading and meshlets | the basics: PBR, shadows, image-based light, most of the post stack ([What runs where](gpu-effects.md#what-runs-where)) |
| GPU times in the profiler | yes, per render pass | no ("GPU n/a"); use the [frame-time probe](rendering-performance.md#measuring-what-a-feature-costs) | yes |
| Model formats | glTF/GLB, OBJ | glTF/GLB, OBJ | glTF/GLB, OBJ, IQM, VOX, M3D |
| Your shaders | [shader interface v2](shader-migration.md), or GLSL 330 (deprecated) | the same | the same |

Window and input come from SDL3 on the first two, and from raylib on the third. Audio, image and font decoding are raylib's on all three, so a game sounds the same everywhere.

**Which one?** The default. Choose SDL3 to stay on SDL's portable GPU API, or raylib for machines without a Vulkan driver when you want that to be the same for everyone. The three draw the same picture to the eye ([Known differences](#known-differences)).

raylib is **frozen**: it keeps working, but gets no new features.

## The default's fallback chain

With `WindowConfig.Backend` left out, `ClientPlugin` probes the machine once per process, before any window opens, and
takes the first backend that can run:

1. **Native Vulkan** (Windows and Linux): the Vulkan loader loads, an instance starts, and a GPU meets the native
   [baseline](#requirements-and-fallback). The probe creates no device and no window.
2. **SDL3** (on Vulkan; Metal on macOS): SDL's own check says it can create its device. Asked only below the
   native baseline, and on macOS.
3. **raylib** (OpenGL 3.3, the last resort): no Vulkan driver at all, as on some VMs, remote desktop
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

Every sample client, and `YetiEditor`, takes `--backend vulkan|sdl3|raylib`:

```sh
cd samples/Sandbox3D.Client && dotnet run -- --backend sdl3
cd samples/Sandbox3D.Client && dotnet run -- --backend raylib
dotnet run --project src/Yeti.EditorApp -- --backend raylib               # YetiEditor's own window on raylib
```

## Picking a backend yourself

`Yeti.Client` brings all three with it. To name one in code, your client project needs a direct reference to its package:

| Backend | Package | Factory |
|---|---|---|
| Native Vulkan | `Yeti.Backend.Vulkan` | `VulkanBackend.Create()` |
| SDL3 | `Yeti.Backend.Sdl3` | `Sdl3Backend.Create()` |
| raylib | `Yeti.Backend.Raylib` | `RaylibBackend.Create()` |

1. In a game made from the templates, add `<YetiReference Include="Yeti.Backend.Sdl3" />` to the client project.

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

Nothing else in the game changes. To let players choose in the settings menu, add `GraphicsSettingsPlugin`: Yeti's three backends are registered by default ([Settings](settings-and-rebinding.md#choosing-the-backend)). The menu calls them "Vulkan (native)", "Vulkan (SDL3)" and "OpenGL"; the `settings.backend.<id>` localization keys override the names.

## Requirements and fallback

**Native Vulkan** needs a GPU and driver with Vulkan 1.3, descriptor indexing, buffer device addresses, `drawIndirectCount` and `uniformBufferStandardLayout`. Roughly: NVIDIA GTX 16xx or RTX 20xx and newer, AMD RX 5000 (RDNA1) and newer, Intel Xe and newer, with a current driver. The Vulkan loader comes with the GPU driver and isn't shipped with the game.

**Below that, the game still runs.** As the default, native Vulkan isn't even tried there: the probe picks SDL3 or raylib. Named in code (`VulkanBackend.Create()`), it logs one line saying why and uses SDL3's device on the same window.

**SDL3** needs a Vulkan driver, which every current GPU driver on Windows and Linux has. If you name SDL3 on a machine without one, the game stops with an error that says so.

**raylib's native library** ships with every game, because audio and decoding use it. On Linux, `libraylib.so` needs `libX11.so.6`, which every desktop distribution has, Wayland sessions included.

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

Native Vulkan runs every rendering feature in these guides, gives real GPU times for each render pass ([Measuring what a feature costs](rendering-performance.md#measuring-what-a-feature-costs)), and adds the options that need newer GPUs:

| GPU feature | Used for |
|---|---|
| Ray queries | [Ray tracing](ray-tracing.md): shadows, occlusion, reflections and global light, when a game turns it on |
| `VK_KHR_fragment_shading_rate` | [Variable-rate shading](rendering-performance.md#variable-rate-shading), when a game turns it on |
| `VK_EXT_mesh_shader` | [Meshlets](large-scenes.md#gpu-driven-meshlets-native-vulkan), when a game turns them on |

At startup the log names the device, why it was chosen and which of these it has ("Native Vulkan device: ...").

**Speed.** It is at least as fast as SDL3 on Yeti's test scenes. The Forest overview on an RTX 4060 laptop, median frame times: 1.55 ms against 1.61 ms at 1600×900, and 2.52 ms against 2.73 ms at 1920×1080.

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

Your shaders (surface shaders, their own vertex and shadow variants, post effects, custom passes) keep working: Yeti translates each one when it loads. A shader written for [shader interface v2](shader-migration.md) (`#version 460`, `YETI_UNIFORM`, `YETI_TEXTURE`) compiles directly; a GLSL 330 one is rewritten into that form first. A shader that form can't hold (a sampler array, a `samplerCube`, a uniform block) fails to load, with an error naming it.

Two conventions differ underneath: native Vulkan draws the window top row first and stores depth reversed. Your shaders see the usual conventions as long as they use `yeti_platform.glsl`'s helpers: `yetiFragCoord()` rather than raw `gl_FragCoord`, and `yetiDepth(d)` for a value read from a depth texture ([Custom shaders](custom-shaders.md#surface-shaders)). On raylib and SDL3 the helpers are exactly the raw values.

**Depth has no far limit.** A perspective camera there stores `near / distance`, so geometry beyond `Camera3D.Far` is never clipped; `Far` is the draw distance (culling, shadow cascades, light clusters, the fog volume). `yetiDepth(d)` returns 0 at the near plane and 1 at infinity, so exactly 1 on the sky. To turn it into a view position, unproject with the projection the renderer gives your shader (for example `RenderPass.Projection`):

```glsl
vec4 p = invProjection * vec4(ndc, yetiDepth(d) * 2.0 - 1.0, 1.0);
vec3 view = p.xyz / max(p.w, 1e-7); // w is 1 / distance: 0 on the sky with an infinite far plane
```

That works on every backend. Test `yetiDepth(d) >= 1.0` for the sky first. A linearization written with the camera's far distance (`near * far / (far - d * (far - near))`) is wrong on native Vulkan: there the distance is `near / (1.0 - yetiDepth(d))`.

### Debug switches

Environment variables for checking and comparing; none is a game setting.

| Variable | What it does |
|---|---|
| `YETI_GPU=<index or name>` | picks the GPU: an index into Vulkan's device list, or part of a device's name (it must meet the baseline). By default a discrete GPU is chosen first |
| `YETI_VK_SYNC_VALIDATION=1` | adds synchronization validation to the validation layers (slow) |
| `YETI_DEBUG_FRAME_GRAPH=N` | at the N-th frame, logs the frame's passes, barriers and the GPU time of each pass |
| `YETI_DEBUG_GPU_PASSES=N` | after 120 frames, collects N frames' GPU times and logs each pass's median (with p10 and p90), their total and the frame's span |
| `YETI_DEBUG_NO_FRAME_GRAPH=1` | records the frame straight to the device, without the render graph |
| `YETI_DEBUG_NO_MESHLETS=1` | draws every mesh through the classic path |
| `YETI_DEBUG_MESHLET_STATS=1` | counts culled meshlets on the CPU into `RenderStats` |

### Validation layers

Debug builds turn on Vulkan's validation layers when they are installed, on native Vulkan and SDL3, and send their messages to the app log. On Windows, install the LunarG Vulkan SDK; on Linux, the `vulkan-validationlayers` package. Without them the log says so once, and everything else works.

## Packaging and RIDs

A RID-specific publish (`publish.cmd`, `publish.sh`, the editor's Publish, or `dotnet publish -r linux-x64`) copies only that platform's native libraries. SDL3 and its shader compilers add about 14 MB on win-x64 and 29 MB on linux-x64.

An ordinary `dotnet build` would copy the natives of every platform the packages ship, about 200 MB, so both backend packages carry a build target that keeps only the platforms they support. Properties in your project override it:

| Property | Default | What |
|---|---|---|
| `YetiSdl3PruneNatives` | `true` | `false` keeps every native SDL3, glslang and SPIRV-Cross ship |
| `YetiSdl3NativeRids` | `win-x64;linux-x64;osx-arm64;osx-x64;osx` | the RIDs to keep, separated by `;` |
| `YetiVulkanPruneNatives` | `true` | the same for the Vulkan memory allocator |
| `YetiVulkanNativeRids` | `win-x64;linux-x64` | the RIDs to keep |

**Building against the engine's source** (a template game with `YetiSource` set, too): a project reference doesn't run a package's build target, so `bin/` gets every platform's natives. To prune them, import the target yourself in the client project:

```xml
<Import Project="path/to/Yeti/src/Yeti.Backend.Sdl3/buildTransitive/Yeti.Backend.Sdl3.targets" />
<Import Project="path/to/Yeti/src/Yeti.Backend.Vulkan/buildTransitive/Yeti.Backend.Vulkan.targets" />
```

Dedicated servers never reference a client backend.

## macOS (experimental)

The SDL3 backend runs on macOS through SDL's **Metal** driver. CI builds it, runs the tests and compiles every engine shader for Metal, but **nobody has seen it render on a real Mac yet**. Treat it as a preview. There is no native Vulkan there.

Nothing changes in your shaders: Yeti compiles them to SPIR-V as on Vulkan, then translates them to Metal's language and caches the result. Two things to know:

- Volumetric fog needs compute writes to 3D textures, which some older Mac GPUs lack; they get distance fog.
- Run with `MTL_DEBUG_LAYER=1` to have Metal check every call.

If you have a Mac, `cd samples/Sandbox3D.Client && MTL_DEBUG_LAYER=1 dotnet run -- --backend sdl3 --device-selftest` should print "Device self-test ... PASS" with "SDL3 Metal". Reports are welcome. Packaging a Mac `.app`, signing and notarization are not covered yet ([Publishing](../PUBLISHING.md)).

## Known differences

The three backends draw the same picture to the eye. Side by side, you can find:

- **Shading** that differs by up to 3 levels out of 255 on lit, fogged and post-processed surfaces: compilers round differently.
- **Edges.** Where an edge passes exactly through a pixel centre, backends can pick the other pixel. It shows only on thin foliage and impostor edges, and in the anti-aliased edges of 2D and UI.
- **Depth.** GPUs without 24-bit depth (some AMD cards) use 32-bit float depth on SDL3, which can move shadow acne slightly.

Limits:

- **SDL3 and native Vulkan** don't load IQM, VOX and M3D models; they raise a clear error. Text input is always on, so on some platforms an input method's candidate window or an on-screen keyboard can appear while no text field has focus.
- **SDL3** has no GPU timings, and assumes the largest texture is 8192×8192. There is no Direct3D 12.
- **raylib** has no compute shaders, so the features that need them fall back ([What runs where](gpu-effects.md#what-runs-where)).

## See also

- [What runs where](gpu-effects.md#what-runs-where), [Migrating your shaders](shader-migration.md) and [Settings and rebinding](settings-and-rebinding.md#choosing-the-backend).
- API: [WindowConfig](xref:Yeti.Client.WindowConfig).
