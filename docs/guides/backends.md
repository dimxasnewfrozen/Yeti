# Choosing a backend

Yeti draws, reads input and opens its window through a **client backend**. Your game code is the same on each one: the
renderers, UI, editor, audio and input actions all go through Yeti's own layer (D-073), so picking a backend is one
setting, not a port. There are two:

| | **raylib** (default) | **SDL3** (opt in, M20) |
|---|---|---|
| Window and input | raylib (GLFW) | SDL3 |
| Graphics | OpenGL 3.3 | SDL's GPU API on **Vulkan**; **Metal** on macOS ([experimental](#macos-experimental)) |
| Platforms | Windows, Linux (also a browser and mobile path) | Windows and Linux, with a Vulkan driver; macOS 12+, experimental |
| Shaders | GLSL 330, compiled by the driver | the same GLSL 330, compiled to SPIR-V by Yeti (and translated to MSL on macOS; cached) |
| Audio, image and font decoding | raylib | raylib (the same code, so it sounds and decodes the same) |
| GPU timings in the profiler | yes | "GPU n/a" (SDL3 has no timestamp queries; use the [frame-time probe](rendering-and-shadows.md#measuring-what-a-feature-costs)) |
| Model formats | glTF/GLB, OBJ, IQM, VOX, M3D | glTF/GLB, OBJ |
| Compute, storage buffers, indirect draws (M22) | no | yes: clustered lighting, TAA, SSR, volumetric fog, GPU particles and foliage |

**Which one?** raylib is the default and runs anywhere OpenGL 3.3 does. Move to SDL3 for the
[advanced visuals](#advanced-visuals-need-sdl3) (clustered lighting, TAA and SSR, volumetric fog, GPU particles and
foliage), for SDL's input and window handling (gamepads, IME placement, high-DPI rules), or to check that your game is
backend-independent. Both draw the
same picture to the eye; side by side, the differences are in anti-aliased edges, 1-pixel lines and small shading
details (see [Known differences](#known-differences)).

## Trying SDL3 on the samples

Every sample client takes `--backend raylib|sdl3`:

```sh
cd samples/Sandbox3D.Client && dotnet run -- --backend sdl3
cd samples/Forest/Forest.Client && dotnet run -- --backend sdl3 --editor   # the in-game editor on SDL3
dotnet run --project src/Yeti.EditorApp -- --backend sdl3                 # YetiEditor's own window on SDL3
dotnet run --project samples/Showcase                                     # the M22 showcase: SDL3 by default
```

## Advanced visuals need SDL3

M22 added features that need compute shaders, storage buffers and indirect draws. SDL's GPU API has them; OpenGL 3.3
doesn't (and macOS caps OpenGL at 4.1, which doesn't either). So the work is split by what each feature needs (D-076):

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

## Switching your game to SDL3

1. Reference the backend package next to `Yeti.Client`. Naming the backend's type needs a **direct** reference:

   ```xml
   <PackageReference Include="Yeti.Backend.Sdl3" Version="..." />
   ```

   In a game made from the templates, add `<YetiReference Include="Yeti.Backend.Sdl3" />` to the client project
   instead (the `yeti-3d` template has the line, commented out).

2. Set `WindowConfig.Backend`:

   ```csharp
   using Yeti.Backend.Sdl3;

   app.AddPlugin(new ClientPlugin(new WindowConfig
   {
       Width = 1280,
       Height = 720,
       Backend = Sdl3Backend.Create(), // leave it out (null) for raylib
   }));
   ```

That's all: nothing else in the game changes. A game can also choose at startup, as the samples do with their flag:
`Backend = useSdl3 ? Sdl3Backend.Create() : null`.

**What the player's machine needs:**

- **A Vulkan driver.** Every current GPU driver on Windows and Linux has one. Without it, the window can't get a GPU
  device and the game stops with an error that says so; there is no automatic fallback to raylib, so offer the choice
  in your launcher or settings if you ship SDL3 to machines you don't control.
- **raylib's native library** still ships with the game, because audio and image and font decoding stay on raylib's
  CPU code (D-074). It opens no raylib window. On **Linux**, `libraylib.so` needs `libX11.so.6`: every desktop
  distribution has it, Wayland sessions included (through the XWayland libraries), but a Wayland-only system without
  libX11 can't load it.

**Validation layers (developers).** Debug builds ask SDL for Vulkan's validation layers, which report misuse of the
GPU API in the log. They are used when installed: on Windows, install the LunarG Vulkan SDK; on Linux, the
`vulkan-validationlayers` package. Without them the log says so once, and everything else works.

## Shaders on SDL3

Your GLSL 330 shaders (surface shaders, post effects, custom passes) work unchanged: Yeti compiles them to SPIR-V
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
