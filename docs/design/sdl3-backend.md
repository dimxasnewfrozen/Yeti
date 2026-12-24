# M20 design: the SDL3 GPU backend

Status: **implemented** (D-074, PR #9, merged 2026-12-20). Originally the M20 design spike; kept as the design record. Author: client-engineer. Date: 2026-12-19.

**Goal.** Add `Yeti.Backend.Sdl3`, a second implementation of the M19 contracts (`IPlatform`, `IGpuDevice`/`ICommandList`, `IAssetImporters`), using SDL3's window, input and GPU API over **Vulkan on Windows and Linux**. Games opt in with `WindowConfig.Backend = Sdl3Backend.Create()`. Raylib stays the default until the SDL3 goldens match within the tolerance in 7.2.

**Recommendation in one paragraph.**

- **Packages:**
  - **SDL3-CS 3.4.20**, with its `.Windows`/`.Linux` native packages (stable SDL 3.4.20)
  - **Glslang.NET 1.2.0**
  - **Vortice.SpirvCross 1.7.0**
  - **SharpGLTF.Core 1.0.7**

  A throwaway prototype on this machine (RTX 4060, Vulkan) checked each one. It created a Vulkan device, compiled all 24 engine shader files in their 19 program pairs and variants, reflected them, drew, read the result back and loaded `robot.glb`. On Linux (WSL, no GPU), the glslang, SPIRV-Cross and SharpGLTF natives worked too.
- **Correction to D-073: keep GL's framebuffer layout on SDL3.** The vertex wrapper negates `gl_Position.y` (next to the depth fix-up), pipelines invert the front face, and the window is drawn to an off-screen back buffer that is blitted to the swapchain with a vertical flip. The prototype showed that rows, `gl_FragCoord`, `gl_FrontFacing`, viewports, scissors, copies and depth values then match the GL device exactly. As a result:
  - no C# renderer changes
  - `yeti_platform.glsl` is the same text as on GL
  - user shaders that read raw `gl_FragCoord` keep working, so D-073 Q8 goes away
- **Shaders:** link both stages in one glslang program. The relaxed rules then merge the loose uniforms of both stages into one std140 block with the same offsets in each, which is exactly the model of "one uniform block per program". Varyings get matching locations by name. Both were verified on every engine shader.
- **Importers and audio:** keep raylib's CPU code: stb images, stb_truetype fonts and raudio, through `Yeti.Backend.Raylib`. These were verified to work alongside an SDL window and a Vulkan device, with no raylib window. Write glTF (SharpGLTF), OBJ, animations, the primitive meshes and the default font in C#.
- **New dependencies:** none beyond the four approved ones. Two decisions about package sub-dependencies are in Q1–Q3.

---

## 1. Packages: pinned and verified

All versions are at least two weeks old today (2026-12-19). Sizes are the native binary for one RID, as published.

| Need | Package id and version (published) | Licence | RIDs shipped | Native size win-x64 / linux-x64 | Verdict |
|---|---|---|---|---|---|
| SDL3 + bindings | **`SDL3-CS` 3.4.20** (2026-11-06) + **`SDL3-CS.Windows` 3.4.20** + **`SDL3-CS.Linux` 3.4.20** | bindings zlib; SDL zlib | `.Windows`: win-x64/x86/arm64; `.Linux`: linux-x64/arm64 | `SDL3.dll` 2.75 MB / `libSDL3.so` 4.63 MB (the package ships it 3 times: `.so`, `.so.0`, `.so.0.4.20`). Managed `SDL3-CS.dll` 1.3 MB | **Recommended.** These are stable SDL **3.4.20** release natives (revision `SDL-3.4.20-release-3.4.20`), with per-OS packages and build provenance. Span overloads mean no allocations |
| SDL3 + bindings (alternative) | `ppy.SDL3-CS` 2026.1002.1 (2026-10-02) | MIT; SDL zlib | win-x64/x86/arm64, linux-x64/x86/arm64/arm, osx, ios, android (31 MB nupkg) | 3.12 MB / 4.43 MB | Runner-up. osu! uses it in production. Its bindings are typed pointers generated 1:1 from the headers. But its natives are built from **SDL main: 3.5.0 development** (`SDL-3.5.0-ea7a2da`), not a stable release |
| SDL3 + bindings | `Silk.NET.SDL` 2.23.0 | MIT | n/a | n/a | **No:** SDL2 only |
| GLSL → SPIR-V | **`Glslang.NET` 1.2.0** (2024-10-29) | wrapper MIT; glslang BSD-3/Apache-2.0 (see D-073 3.2) | win-x64/arm64, linux-x64/arm64, osx-x64/arm64 | `glslang.dll` 7.46 MB / `libglslang.so` 19.3 MB; managed 32 KB | **Recommended.** It is the glslang C API itself: program linking, `VulkanRulesRelaxed`, `AutoMapBindings`/`AutoMapLocations`, `SetDefaultUniformBlockSetAndBinding`, binding shifts. Risks: a single maintainer, no release for two years, and natives built from a fork (`sinnwrig/glslang-zig`, built with Zig) whose glslang revision isn't stated |
| GLSL → SPIR-V (alternative) | `Silk.NET.Shaderc` 2.23.0 + `Silk.NET.Shaderc.Native` 2.23.0 (2026-01-23) | MIT / Apache-2.0 | win, linux, osx (x64/x86/arm) | 6.96 MB / 9.22 MB | Workable fallback, but **shaderc is a different library**: Google's wrapper around glslang plus SPIRV-Tools, also pulling in `Silk.NET.Core`. It exposes `set_vulkan_rules_relaxed` (checked in the native exports) but **compiles one stage at a time**. That means no merged uniform block and no varying matching by name; see 3.2. Needs the maintainer's ruling (Q2) |
| SPIR-V reflection | **`Vortice.SpirvCross` 1.7.0** (2026-11-24) + its dependency **`Vortice.SPIRV` 1.0.7** (managed, 87 KB) | MIT; SPIRV-Cross Apache-2.0 | win-x64/arm64, linux-x64/arm64, osx, android | `spirv-cross.dll` 2.33 MB / `libspirv-cross.so` 4.34 MB | **Recommended.** Raw C API (`spvc_*`), targets `net10.0`, actively maintained. The android natives make the package heavy (see 6.1) |
| SPIR-V reflection (alternative) | `Silk.NET.SPIRV.Cross` 2.23.0 + `.Native` + `Silk.NET.SPIRV` + `Silk.NET.Core` | MIT / Apache-2.0 | win, linux, osx (x64/x86/arm) | 2.96 MB / 3.89 MB | Fallback. Silk.NET 2.x is in maintenance while 3.0 is developed |
| SPIR-V reflection | `SPIRV-Cross.NET` 1.0.2 | MIT | linux, osx only | n/a | **No:** no win-x64 native |
| glTF | **`SharpGLTF.Core` 1.0.7** (2026-09-12) | MIT | managed | 536 KB managed; depends on `System.Text.Json` (in the BCL on net10) | **Recommended.** `SharpGLTF.Runtime`/`Toolkit` are not needed |

**Prototype.** The prototype is a throwaway console app in the scratchpad (net10.0, win-x64). It used `ppy.SDL3-CS` for the full GPU test; that test was then re-run against the stable `SDL3-CS.Windows` 3.4.20 `SDL3.dll`, with the same results. The `SDL3-CS` 3.4.20 bindings themselves were smoke-tested separately (device, claim, swapchain clear).

| Check | Result |
|---|---|
| `SDL_CreateGPUDevice(SPIRV, debug, "vulkan")` | OK. Driver `vulkan`, NVIDIA GeForce RTX 4060 Laptop GPU, driver 560.94. Drivers compiled in: direct3d12 and vulkan (Linux: vulkan). **Validation layers not found** on this machine (see 6.3) |
| Window and swapchain | Claimed. Swapchain format **B8G8R8A8_UNORM**. Display scale 1.25 with a 256×256 swapchain: on Windows, window coordinates are pixels. Mailbox and immediate present modes are supported |
| Formats | D24_UNORM and D32_FLOAT are both depth+sampler capable here. RGBA8 MSAA ×4 and ×8 work. RGBA16F works as a target |
| Engine shaders | **19/19 program pairs compile** (the 24 files with the default, skinned, shadow and max-limit variants): 2–12 ms per pair, 57 ms for the first one (glslang init). WSL/Linux: 19/19 as well |
| Merged uniform block | In every pair, the vertex and fragment blocks have **identical member offsets**. lit: 2,128 B at the default light limits, **11,360 B at the maximum limits** (16 directional, 64 point, 64 spot, 16 shadowed spot, 16 shadowed point) |
| Varyings | Vertex outputs and fragment inputs have the same location for every name, in all 19 pairs |
| SPIRV-Cross reflection | Blocks (set, binding, size, member offsets), sampled images (set, binding) and stage inputs (locations) are all reflected |
| Draw + readback | GL's CCW triangle in NDC y 0..1 lands on memory **rows 32..62** of a 64-row target, the same rows as on GL. `gl_FragCoord.y` at row 40 = 40.5, as on GL. `gl_FrontFacing` is true with a CW pipeline front face |
| `firstInstance` | Honoured for per-instance streams (instance 1 read) |
| `UByte4` | A `UBYTE4` attribute read as `uvec4` and widened by a macro gave 200 for 200 |
| Depth copy | `SDL_CopyGPUTextureToTexture` D32F→D32F, then downloaded: the covered depth is **0.5**, exactly the GL value for z_ndc 0 (after the z fix-up), and the cleared depth is 1 |
| Load-time upload | Its own command buffer (copy pass), fence-waited: 1.9 ms for buffers plus a texture |
| Pipeline creation | 70 ms cold; 0.7 ms on a later run (the driver's disk cache) |
| Uniform push sizes | 4/16/32/64 KB pushes were accepted with no error, but **without validation layers that proves nothing** (see 2.6) |
| glTF | `robot.glb` loaded by SharpGLTF in 162 ms: 14 meshes, 19 primitives, 1 skin with 43 joints, 14 animations. `JOINTS_0` is u8×4 and the indices are u16. Same result on Linux |
| raylib alongside SDL | With an SDL window and a Vulkan device open and **no raylib window**: `InitAudioDevice` ready, `LoadSound` + `PlaySound` playing, `LoadImageFromMemory` (PNG) and `LoadFontData` (TTF) OK |
| SDL extras | `SDL_LoadPNG` (new in SDL 3.4) decoded a sample PNG (RGB24). System cursors and `SDL_StartTextInput` OK. **`SDL_GetClipboardText` returned an empty string right after `SDL_SetClipboardText`** in the console prototype; check this in step P1 |
| Linux natives | `libSDL3.so` needs only libc and libm (X11, Wayland and the Vulkan loader are loaded at run time). `libglslang.so` and `libspirv-cross.so` need only libc and libstdc++. **`libraylib.so` needs `libX11.so.6`.** The SDL device couldn't be created in WSL because there's no Vulkan ICD there: expected, and not tested further |

**Prototype cleanup:** the prototype, the downloaded nupkgs and the extracted natives were deleted from the scratchpad after the run (see the hand-off).

---

## 2. Mapping the device contract onto SDL_gpu

### 2.1 Conventions: corrected

D-073 assumed SDL3 would use its native conventions (`OffscreenFlipY = false`, `FragCoordOriginTopLeft = true`). **This doc proposes the opposite: on SDL3 the framebuffer keeps GL's memory layout.**

| Mechanism | Effect |
|---|---|
| The vertex wrapper adds `gl_Position.y = -gl_Position.y;` before the existing z fix-up `gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;` | NDC −1 maps to framebuffer row 0, as on GL (verified) |
| Pipelines invert the front face (`FrontCcw` → `SDL_GPU_FRONTFACE_CLOCKWISE`) | `gl_FrontFacing` and culling behave exactly as on GL (verified) |
| The window draws into a back buffer (RGBA8, or MSAA plus a resolve), then `SDL_BlitGPUTexture` to the swapchain with `SDL_FLIP_VERTICAL` | The player sees it the right way up. The swapchain's BGRA8 format and the write-only swapchain stop mattering, and screenshots read the back buffer |

**Results:**

- `RectI` keeps its documented meaning (GL window coordinates = the first rows in memory) and passes straight through to `SDL_SetGPUViewport`/`SDL_SetGPUScissor`/copy regions. A sub-viewport maps NDC −1 to row `y` and +1 to row `y+h` on both backends.
- `gl_FragCoord`, `dFdy` and `texelFetch` coordinates mean the same memory rows as on GL. So `decal.frag`, `ssao.frag`, the dither sites in `lit.frag`/`impostor.frag`, and **user shaders that read raw `gl_FragCoord`** work unchanged.
- C# needs no changes:
  - `RenderSurface.Pixels`/`Projection`
  - `Batch2D.ForSurface`
  - `MeshDraw`'s flip
  - the `viewRect`/`depthTexel` uniforms

  Without the trick, each of these would need a "flipped" audit.
- Textures uploaded "rows top-down" are sampled the same way: v=0 is the first row on both backends.
- `GpuConventions` for SDL3 becomes `(OffscreenFlipY: true, ClipDepthZeroToOne: true, FragCoordOriginTopLeft: false)`, plus one new field, `FlipClipY: true`, which tells the preprocessor to add the negation. `ShaderPreprocessor.PlatformSource` returns the GL text for it. Today it throws for any non-GL conventions.
- **Cost:** one full-screen blit per frame (on the order of 0.1 ms; measure it in G1's bench). The blit would be needed anyway for readback (the swapchain is write-only) and for MSAA.
- **The alternative** (native top-left, as D-073 planned) saves the blit, but needs:
  - every C# `Offscreen` check audited
  - a new target-height uniform for `yetiFragCoord`
  - `yetiTargetUv` helpers for the decal and SSAO math
  - the Q8 warning for user shaders

  Not recommended. Q4 asks the maintainer to choose.

**Depth.** The z fix-up maps GL's −1..1 onto 0..1, exactly as GL's default depth range does, so the depth buffers hold the same values (0.5 verified). Shadow biases, SSAO and decals are unchanged. `SetViewport(minDepth, maxDepth)` maps to the SDL viewport's depth range in the same way.

### 2.2 Device members

| `IGpuDevice` member | SDL3 |
|---|---|
| `Name`, `Warning`, `Frame` | `"SDL3 Vulkan (<device name>)"`. Warnings are as on GL (each once in Debug) |
| `Caps` | `MaxTextureSize`: SDL 3.4 has no limit query that the spike could find, so assume 8192 and fail loudly on creation (open item). `MaxMsaa`: the highest count `SDL_GPUTextureSupportsSampleCount` accepts. `TimestampQueries` = **false**. `SamplerObjects` = true. `FramesInFlight` = 2 (SDL's default, `SDL_SetGPUAllowedFramesInFlight`, 1–3). `DebugGroups` = true |
| `Conventions` | See 2.1 |
| `White` | A 1×1 RGBA8 texture uploaded at creation |
| `SwapchainFormat` | `Rgba8`: the back buffer's format, which pipelines target. The real swapchain (BGRA8) is touched only by the blit |
| `CompletedTimestamps` | Always empty |
| `CreateBuffer(desc, initial)` | `SDL_CreateGPUBuffer` with usage `VERTEX`/`INDEX` (`BufferUsage.Uniform` has no SDL3 buffer: uniforms are pushed, 2.7). `initial` goes through a load-time upload (2.4) |
| `CreateTexture(desc)` | `SDL_CreateGPUTexture`. Formats: `Rgba8`→`R8G8B8A8_UNORM`, `Rgba16F`→`R16G16B16A16_FLOAT`, `Rgba32F`→`R32G32B32A32_FLOAT`, `R32F`→`R32_FLOAT`, `R8`→`R8_UNORM`, `Depth32F`→`D32_FLOAT`, and `Depth24`→`D24_UNORM` when `SDL_GPUTextureSupportsFormat` allows it, **else `D32_FLOAT`** (SDL only promises one of the two; AMD lacks D24). Usage: `Sampled`→`SAMPLER`, `RenderTarget`→`COLOR_TARGET` or `DEPTH_STENCIL_TARGET`, and **`MipLevels > 1` adds `COLOR_TARGET`**, which `SDL_GenerateMipmapsForGPUTexture` needs. MSAA textures can't be `SAMPLER`; they only resolve, as on GL. **M21 CT1:** `Bc1`/`Bc4`/`Bc5`/`Bc7` → `BC1_RGBA_UNORM`/`BC4_R_UNORM`/`BC5_RG_UNORM`/`BC7_RGBA_UNORM`, sampled only (no `COLOR_TARGET`, even with mips, which come from the file); a render-target, multisampled or unsupported compressed texture throws |
| `SupportsFormat(format)` | M21 CT1: uncompressed formats always; each BC format as `SDL_GPUTextureSupportsFormat(…, SAMPLER)` answered once at creation (Vulkan's `textureCompressionBC`, every desktop GPU). Loaders decode on the CPU where it is false |
| `GetSampler(desc)` | `SDL_CreateGPUSampler`, cached by `SamplerDesc`: filters, mipmap mode (`None` → NEAREST with `max_lod = 0`), `Repeat`/`Clamp`/`Mirror` → `REPEAT`/`CLAMP_TO_EDGE`/`MIRRORED_REPEAT`, and `Compare` → `enable_compare` + `compare_op` |
| `SetTextureSampler`/`TextureSampler` | Per-texture `SamplerDesc` state. A binding with a default sampler uses `GetSampler(TextureSampler(t))` |
| `CreateShader(desc)` | Section 3: preprocess, compile (cache first), reflect, patch bindings, then two `SDL_CreateGPUShader` (SPIR-V, entry `main`, `num_samplers` = distinct units per stage, `num_uniform_buffers` = 1 if the stage reads the block) |
| `GetPipeline(desc)` | `PipelineCache<T>` keyed by `PipelineDesc` → `SDL_CreateGPUGraphicsPipeline` (2.5) |
| `Describe`, `Reflect` | Stored with the handle |
| `FrameCommands` | The recording command list between `BeginFrame` and `EndFrame` |
| `UploadBuffer`/`UploadTexture`/`UploadMipmaps`/`UploadCopy` | Load-time batch (2.4) |
| `Destroy(...)` | Invalidates the handle at once. `SDL_ReleaseGPU*` runs at the end of the frame (SDL defers the real free until the command buffers using it complete). `Destroy(shader)` also drops its pipelines (`PipelineCache.RemoveShader`) |
| `CollectIdle()` | M21 (D-075): called instead of a frame while minimized. SDL only frees released objects when work is submitted, so: if the previous idle submission's fence hasn't signalled (`SDL_QueryGPUFence`), nothing; otherwise, when objects are waiting, the pending load batch is submitted, the objects are released to SDL, and one empty command buffer is submitted with a fence (`SDL_SubmitGPUCommandBufferAndAcquireFence`). Never waits; the fence is released at the next frame or `Dispose` |
| `BeginFrame(w, h)` | Returns null when minimized (`w`/`h` = 0). Otherwise it (re)creates the back buffer for the window's pixel size and MSAA, and starts a recording command list. No SDL call yet (2.3) |
| `EndFrame(cmd)` | Replays the frame into one `SDL_AcquireGPUCommandBuffer` (2.3); `SDL_WaitAndAcquireGPUSwapchainTexture`; flipped blit; `SDL_SubmitGPUCommandBufferAndAcquireFence` when readbacks are pending (as built: it waits for that fence and delivers them in the same `EndFrame`), else `SDL_SubmitGPUCommandBuffer`. SDL presents on submit; `IWindowSurface.Present` only waits for the frame cap |
| `Dispose` | `SDL_WaitForGPUIdle`, release everything, `SDL_ReleaseWindowFromGPUDevice`, `SDL_DestroyGPUDevice` |

### 2.3 Command list: record, then replay

The contract is record-then-submit (D-073). SDL3 has no CPU-visible vertex memory, but the transient ring is written *inside* passes and must be on the GPU before the pass that reads it. So the SDL3 command list **records compact structs** (handles, rects, offsets, and indices into a per-frame byte arena for uniforms and uploads) and **replays at `EndFrame`**:

1. **Leading copy pass:**
   - the transient ring: one `SDL_MapGPUTransferBuffer(cycle: true)` + memcpy of the used bytes + `SDL_UploadToGPUBuffer` into the frame's ring buffer (`VERTEX | INDEX` usage, grown before replay if the frame used more)
   - every in-frame `UpdateBuffer`/`UpdateTexture`, from the same transfer buffer

   Hoisting uploads is legal because of D-073's rule that a region is written at most once per frame, before anything reads it, which `RecordingDevice.Validate` checks in CI.
2. **Then the stream in order:**
   - render passes
   - `GenerateMipmaps` (`SDL_GenerateMipmapsForGPUTexture`, outside passes)
   - `CopyTexture` and `Readback`, as their own short copy passes **at their position**, because they read rendered content (the decal depth copy happens between camera sections)
3. **Finally:** the flipped blit to the swapchain.

**Window-pass planning (M21 performance, D-074 addendum), before replay; pixels are unchanged:**
- **Clear fold across passes:** a window pass that holds only a clear folded into its load ops (the runner's clear at the start of the frame) is skipped, and its load ops move to the next window pass, unless something in between reads the window (a window readback keeps it).
- **In-pass MSAA resolve:** with a multisampled back buffer, the last window pass stores with `RESOLVE` into the resolve texture, instead of a separate resolve pass that loads and stores every sample again before the blit. A window readback after it reads the resolve texture.

| `ICommandList` member | SDL3 |
|---|---|
| `UpdateBuffer`/`UpdateTexture` | Bytes are copied into the arena now and uploaded in the leading copy pass. Rows are top-down, which is SDL's order too: no flip. `cycle: true` only when the write covers the whole resource (dynamic bone texture, CPU-skinned streams); otherwise `cycle: false`. Block-compressed data (M21 CT1) is whole 4×4 blocks: the region must start on a block and cover whole blocks or reach the level's edge, and the transfer's `pixels_per_row`/`rows_per_layer` round up to 4 (Vulkan wants a row length that is a multiple of the block width, which a 2×2 or 1×1 mip isn't) |
| `GenerateMipmaps` | `SDL_GenerateMipmapsForGPUTexture` at its position |
| `CopyTexture` | A copy pass with `SDL_CopyGPUTextureToTexture`; same format and size; depth→depth works (verified). SDL forbids depth↔colour copies, and the contract already does |
| `Transient(bytes, usage, out span)` | A slice of a CPU arena. The returned `BufferSlice` names the frame's ring buffer and offset; the GPU buffer is resolved at replay, so the ring may grow mid-frame. Offsets aligned to 16 |
| `BeginRenderPass(desc)` | `SDL_BeginGPURenderPass`. Colour: load/clear/dont-care, store/dont-care/**`RESOLVE`** (+ `resolve_texture`). Depth: `clear_depth`, `stencil_*` dont-care. `RenderPassDesc.Swapchain` → the back buffer: MSAA passes store, and the final resolve happens once at the end of the frame. Viewport = the whole target. The scissor is reset (a pass begins with none) |
| `EndRenderPass` | `SDL_EndGPURenderPass` |
| `SetViewport` | `SDL_SetGPUViewport(x, y, w, h, min, max)`: `RectI` unchanged (2.1) |
| `SetScissor(null)` | `SDL_SetGPUScissor` with the whole target (SDL has no "off") |
| `ClearRect(rect, color, depth)` | A built-in clear pipeline per (colour formats, depth format, sample count, colour on/off, depth on/off): a full-screen triangle in a viewport = `rect`, scissor = `rect`. The viewport's depth range is set to `minDepth = maxDepth = depth` (the exact value is written), with depth test `ALWAYS` and write on. As built (M20 G1), the colour goes to **fragment uniform slot 0** and the next draw re-pushes its program's block. Then the previous pipeline, viewport and scissor are rebound. **Fold:** a full-target `ClearRect` that is the first command of a pass becomes the pass's load op at replay (the camera sections' first clear); a window pass left with nothing else is then folded into the next one (above) |
| `BindPipeline` | `SDL_BindGPUGraphicsPipeline`, plus "uniforms and samplers dirty" when the shader changed |
| `BindVertexBuffers` | `SDL_BindGPUVertexBuffers`. **Per-instance streams are bound at `offset + firstInstance × stride`, and draws pass `first_instance = 0`.** This is what `GlDevice.PrepareDraw` does, and it keeps `gl_InstanceIndex` (which relaxed mode maps `gl_InstanceID` to) equal to GL's `gl_InstanceID`. SDL documents that `first_instance` breaks the instance-ID built-ins |
| `BindIndexBuffer` | `SDL_BindGPUIndexBuffer`: 16- or 32-bit |
| `BindTextures` | Updates a 16-entry unit table (texture, sampler); the actual bind happens at draw (2.6) |
| `PushUniforms(block)` | Merges the dirty members into the program's CPU shadow block; pushed at draw (2.7), and since M21 only when its bytes changed since the last push in the pass |
| `Draw`/`DrawIndexed` | Flush the dirty samplers and uniforms, then `SDL_DrawGPUPrimitives`/`SDL_DrawGPUIndexedPrimitives` (`vertex_offset` = `baseVertex`, `first_instance` = 0) |
| `Readback(source, done)` | A copy pass with `SDL_DownloadFromGPUTexture` into a download transfer buffer, plus a fence. When the fence signals (a later `EndFrame`, usually 2 frames on), it maps the buffer and runs `done`. For the swapchain/back buffer, rows are flipped to top-down, as the GL device does after `glReadPixels`. Depth24 reads back as 32-bit |
| `Timestamp(query)` | No-op (`Caps.TimestampQueries = false`; the profiler shows "GPU n/a", D-073 Q9). SDL_gpu.h 3.4.x has no query API |
| `PushDebugGroup`/`PopDebugGroup` | `SDL_PushGPUDebugGroup`/`SDL_PopGPUDebugGroup` (RenderDoc labels); `SDL_InsertGPUDebugLabel` for markers |

### 2.4 Uploads outside a frame

`IGpuDevice.Upload*` at load time go into a **pending load command buffer**: one transfer buffer per batch, a copy pass, and the uploads in it.

- **When it's submitted:**
  - at the next `BeginFrame`
  - when the staged bytes pass a threshold (a `DeviceOptions` setting, default 64 MB)
  - on `Dispose`
- **No fence wait.** SDL executes command buffers in submission order on one queue, so the first frame that reads the data is ordered after it. (The prototype waited only to measure it: 1.9 ms.)
- **Rule:** `RecordingDevice` already reports a load-time upload made while a frame is open (`LoadUploadInsideFrame`).

### 2.5 Pipelines

`PipelineDesc` → `SDL_GPUGraphicsPipelineCreateInfo`:

- **Shaders:** the program's two `SDL_GPUShader`s.
- **Vertex input:**
  - one `SDL_GPUVertexBufferDescription` per stream (slot = stream index, `pitch` = stride, instance rate for `PerInstance`)
  - one attribute per `VertexAttribute`: `Float..Float4` → `FLOAT..FLOAT4`, `UByte4Norm` → `UBYTE4_NORM`, `UByte4` → **`UBYTE4` (uint)**, `UShort4` → **`USHORT4` (uint)**; the shader side is in 3.1
  - SDL allows 16 buffers and 16 attributes; Yeti uses at most 8 streams and locations 0..15
- **Shader inputs with no stream.** GL feeds a disabled attribute its current constant value; Vulkan has no such value. A shader input missing from the layout (for example `vertexColor` on a mesh without colours) gets an extra binding to a 16-byte "defaults" buffer with `pitch = 0`, holding the value GL gives today.
  - **Open item for G1:** confirm on GL which constant that is (raylib left white or `(0,0,0,1)` in the context), and confirm that SDL accepts pitch 0.
- **State:**
  - primitive: `Triangles`/`Lines`/`Points` → `TRIANGLELIST`/`LINELIST`/`POINTLIST`
  - blend: the factors and ops map one to one; `ColorMask` → `color_write_mask` + `enable_color_write_mask`
  - depth: test, write and compare
  - cull: `None`/`Back`/`Front`, with `front_face` inverted (2.1)
  - `enable_depth_clip = true`
  - target formats and sample count from `TargetFormats`/`SampleCount`
- **Points.** No engine code draws points today. A user pipeline with points needs `gl_PointSize` written; the preprocessor adds `gl_PointSize = 1.0;` to the wrapper when the vertex source doesn't write it.
- **Cache and warm-up.** Pipelines are cached by value, as in `PipelineCache<T>`, and created when the renderer first asks for them (`GetPipeline`). They are **not** pre-warmed: creation costs about 70 ms cold, so a pipeline's first use can hitch. Drivers keep their own disk cache (0.7 ms on a later run). The native Vulkan backend's persistent pipeline cache (D-077) addresses first-use hitches; SDL3 gets no warm-up of its own.

### 2.6 Samplers and binding slots

**SDL's SPIR-V layout** (SDL_gpu.h, `SDL_CreateGPUShader`):

- vertex stage: set 0 holds the sampled textures, then storage textures, then storage buffers; set 1 holds the uniform buffers
- fragment stage: the same in sets 2 and 3
- bindings in a set run 0..n-1
- the limits per stage are 16 samplers (`MAX_TEXTURE_SAMPLERS_PER_STAGE`) and 4 uniform slots

**Mapping Yeti's logical units (0..15, the documented contract) onto them:**

1. **Slot by unit.** For each stage, take the *distinct* logical units its samplers use (from `ShaderReflection.Textures`, built by name through `TextureUnits.Fixed` or the lowest free unit, unchanged) and sort them in ascending order. A sampler's binding is its unit's index in that list. The SPIR-V `DescriptorSet`/`Binding` decorations are patched in place: a few words per sampler, as the prototype did.
2. **Aliasing.** Samplers that share a unit share a binding. Vulkan allows two variables of one type on one binding. This matters for `terrain.frag`:
   - it declares **17 samplers**, more than SDL's 16
   - its 4 normal maps share units 7–10 with albedos 4–7
   - by unit it uses 13 bindings

   The prototype checked that the patch and reflection work; the validation-layer check is in Q1 (6.3).
3. **Per-stage tables.** A unit can be in both stages (`terrainHeight`: vertex and fragment). The device keeps the vertex and fragment slot lists per program, and at draw time calls `SDL_BindGPUVertexSamplers(0, …)`/`SDL_BindGPUFragmentSamplers(0, …)` with the unit table's entries for those units, only when they changed.
4. **Units the engine left unbound** get a 1×1 `(0,0,0,1)` texture, which is what an unbound GL unit samples. SDL requires every declared slot to be bound.
5. **Sampler arrays** (`sky.frag: uniform sampler2D faces[6]`): SDL creates one descriptor per binding, so arrays aren't supported. The preprocessor splits `uniform sampler2D faces[6];` into `faces_0..faces_5` (consecutive units, as today) and rewrites constant indices `faces[3]` → `faces_3`. A non-constant index is a compile error with a clear message (no user shader in the samples does this).
6. **Depth textures** are sampled as `sampler2D` (`.r`), as on GL. Linear filtering of D24/D32 isn't guaranteed by Vulkan; the device checks this when it creates the device and falls back to nearest with one warning.

### 2.7 Uniforms

- **One block per program, shared by both stages.** Linking both stages in one glslang program makes relaxed mode merge the loose uniforms into one global default block with identical std140 offsets in both stages; this was verified on all 19 pairs.
  - The device builds `ShaderReflection` from SPIRV-Cross (names, types, offsets, array strides), so `UniformWriter` writes the same bytes both stages read. **No scatter map** is needed, unlike D-073 2.4's plan.
  - `ShaderReflection` gains an internal factory that takes explicit offsets and strides. Today `Build` computes them itself.
- **Sets.** glslang is given set 1, binding 0 for the default block (`SetDefaultUniformBlockSetAndBinding`). A per-stage value made the link fail, because the merged block must agree. After linking, the fragment SPIR-V's set-1 decoration is patched to 3.
- **Push.**
  - `PushUniforms` merges dirty members into the program's CPU shadow block. The GL device already keeps one, for pushes made between frames.
  - At draw, if the shadow block changed or a different program was pushed last, call `SDL_PushGPUVertexUniformData(slot 0, …)` and `SDL_PushGPUFragmentUniformData(slot 0, …)`.
  - SDL keeps pushed data for the rest of the command buffer, so unchanged blocks aren't re-pushed.
  - **Length:** each stage pushes only up to the highest byte it reads (`spvc_compiler_get_active_buffer_ranges`). lit's vertex stage reads 328 of 2,128 bytes.
- **Size limit.**
  - SDL's internal uniform buffer is 32 KB (`UNIFORM_BUFFER_SIZE` in `SDL_sysgpu.h`).
  - Vulkan only guarantees `maxUniformBufferRange` = 16 KB.
  - **Rule:** a reflected block over 16,384 bytes fails `CreateShader` with a message naming the light limits. lit at the maximum limits is 11,360 bytes, so every allowed `Lighting` setting fits.
  - The prototype's 64 KB push wasn't rejected, but that run had no validation layers, so the limit has to be ours.
- **`std140` details.** `mat3` = three vec4 columns, and array strides round up to 16; both already match `UniformLayout`. `bool` is a 4-byte int.

### 2.8 The swapchain, MSAA, frame pacing

| Item | Design |
|---|---|
| Back buffer | RGBA8 at the window's pixel size; with `MsaaSamples > 0`, an MSAA texture plus a 1-sample resolve texture. Recreated on resize (`SDL_EVENT_WINDOW_PIXEL_SIZE_CHANGED`) |
| MSAA resolve | M21: in the last window pass (its colour attachment stores with `RESOLVE` into the resolve texture), not a separate pass (2.3) |
| Present | `SDL_WaitAndAcquireGPUSwapchainTexture` at the end of replay. If it returns null (minimized), skip the blit and still submit |
| VSync | `SDL_SetGPUSwapchainParameters`: `VSYNC`; without vsync **`MAILBOX`, falling back to `IMMEDIATE`** (M21: windowed `IMMEDIATE` cost about 0.3 ms per frame on NVIDIA/Windows). Composition `SDR` |
| Frame cap | `IWindowSurface.Present` sleeps to `TargetFps` with `SDL_DelayPrecise`. `WindowRequest`'s rule applies: with vsync on and no cap, cap at the monitor's refresh rate |
| Frames in flight | 2 (SDL's default); a setting through `DeviceOptions` |

---

## 3. Shaders

### 3.1 From the preprocessor's output to Vulkan SPIR-V

`ShaderPreprocessor.Prepare` stays the shared front end: defines, includes, vertex input locations and the `main` wrap. The SDL3 path adds:

1. **The wrapper** (`WrapMain`, driven by `GpuConventions`): `gl_Position.y = -gl_Position.y;` when `FlipClipY`, then the existing z fix-up, plus `gl_PointSize = 1.0;` if the source never writes it.
2. **`UByte4`/`UShort4` inputs.** After `AssignLocations`, `layout(location = 6) in vec4 vertexBoneIndices;` (or `vertexBoneIds`) becomes:

   ```glsl
   layout(location = 6) in uvec4 yeti_vertexBoneIndices_u;
   #define vertexBoneIndices vec4(yeti_vertexBoneIndices_u)
   ```

   Verified: 200 in, 200 out; `yeti_vertex.glsl` compiles unchanged. This settles D-073 S7c's "uint input or widen on upload" in favour of the uint input: no upload change, and 4 bytes per vertex instead of 16.
3. **Sampler arrays** are split (2.6 #5).
3b. **Read-only storage images** (M22 fix): SDL_gpu binds a read-only storage texture, in graphics and compute stages, as a sampled image (`VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE`, HLSL `Texture2D` semantics). `Sdl3ShaderRewrites` turns `layout(fmt, binding = N) readonly uniform image2D/image3D x;` into `layout(binding = N) uniform texture2D/texture3D x;` (with `GL_EXT_samplerless_texture_functions`), `imageLoad(x, p)` into `texelFetch(x, p, 0)` and `imageSize(x)` into `textureSize(x, 0)`; `SpirvReflector` counts separate images as read-only storage textures. Shaders keep writing `readonly image*` with `imageLoad`/`imageSize` (used directly, not passed to functions); read-write compute images stay storage images.
4. **`#version 330` stays.** glslang accepts it with `ClientType.Vulkan` and `VulkanRulesRelaxed`, so the source isn't rewritten to 450: no layout qualifiers are added by hand.

**Compiler settings (Glslang.NET):**

- stage inputs: GLSL source, Vulkan 1.0 client, SPIR-V 1.0
- messages `SpvRules | VulkanRules`
- shader options `VulkanRulesRelaxed | AutoMapBindings | AutoMapLocations`
- default block at set 1, binding 0
- link both stages in one `Program`, then `MapIO()`
- generate SPIR-V per stage with the optimizer on

**What relaxed mode does with GLSL 330:**

- **Loose uniforms** are gathered into `gl_DefaultUniformBlock` (2.7).
- **Varyings** get locations from the program's I/O mapper, matched by name across stages, so D-073's per-program name table isn't needed. All 19 pairs verified. Compiling stages separately also matched in lit, but only because both declare in the same order.
- **`gl_VertexID`** becomes `gl_VertexIndex`, and **`gl_InstanceID`** becomes `gl_InstanceIndex`. The disassembly checked this: no `BaseVertex`/`BaseInstance`, no `DrawParameters` capability.
  - `gl_VertexIndex` includes `firstVertex`/`baseVertex`, as GL's `gl_VertexID` does.
  - `gl_InstanceIndex` includes `firstInstance`, which GL's `gl_InstanceID` does not. **That is why the device passes `firstInstance = 0` and offsets the instance streams instead (2.3).** With that, both built-ins behave as on GL.

**Error messages.** Injected lines shift line numbers. The preprocessor should put `#line` directives after each injected block (defines, platform include, rewrites), so glslang's errors point at the user's file and line. This helps GL too, so a small shared change in S1.

### 3.2 Why linking matters (and the shaderc question)

shaderc (Q2) compiles one stage at a time. With it:

- **Each stage gets its own default block**, laid out only from its own uniforms. In the separate-compile run, lit's vertex block was 328 B with 7 members and its fragment block was 1,808 B with 53 members. The device would need D-073 2.4's scatter map from the program block to each stage's block.
- **Varyings are auto-located in declaration order** per stage, which breaks whenever a user declares them in a different order. That would need the name table.

Both are doable, but linking removes them. This is the main reason to use glslang's own API.

### 3.3 Build time, run time and caching

**Both, with one cache.**

- **Run time (always).** `Sdl3ShaderCompiler` compiles any program at `CreateShader`: user surface shaders, post effects, hot reload, and engine variants for non-default light limits.
  - Light limits are a game setting (AGENTS rule 10), so the compiler has to ship with games anyway.
  - The 19 engine pairs take about 0.2 s cold on this machine (about 0.5 s in WSL).
- **Persistent cache.** The key is SHA-256 over:
  - the preprocessed vertex and fragment text
  - the compiler options
  - the Glslang.NET package version
  - a Yeti shader-ABI number, bumped when the preprocessor's SDL rules change

  The value is both SPIR-V blobs plus the reflection (members, offsets, strides, sampler names → units → per-stage bindings, inputs) in a small binary format. It lives under `SDL_GetPrefPath`-style per-user storage, `<prefs>/Yeti/<app>/shader-cache/`, which is a `DeviceOptions` setting (rule 10). Any read error is a miss.
- **Build time (engine defaults).** A generated **cache seed** covers the engine programs at the default limits: about 30 entries (19 pairs × the variants the samples use), about 600 KB, embedded in `Yeti.Backend.Sdl3`.
  - The tool `tools/sdl3-shader-seed`, which references the backend through `InternalsVisibleTo`, runs the real preprocessor and compiler and writes the seed. CI runs it with `--verify`, like `dotnet format --verify-no-changes`.
  - The list of programs comes from the command-stream snapshots of the sample scenes, so it can't drift silently. A seed miss only costs a run-time compile and one Debug log line.
  - **Why not an MSBuild compile step:** it would need glslang's native library on every build machine inside the build graph, and it would compile on every engine build. A checked-in seed with a verify step is deterministic and cheap.
- **Shipping without the compiler** (a publish-time precompile of user shaders by `Yeti.Build` and a package split) is a later step, and only worth it if the about 10 MB (win-x64) / 24 MB (linux-x64) of compiler natives matters to someone.

### 3.4 `yeti_platform.glsl` on SDL3

With 2.1, it is **the GL text, unchanged**:

- `yetiNdcToUv(ndc) = ndc * 0.5 + 0.5`
- `yetiFragCoord() = gl_FragCoord`
- `yetiFrontFacing() = gl_FrontFacing != (flipFacing != 0)`

`flipFacing` is set by the same C# as today (`OffscreenFlipY` stays true). `PlatformSource` accepts any conventions with `OffscreenFlipY && !FragCoordOriginTopLeft`. The custom-shader docs need no SDL3 caveat.

---

## 4. Platform

### 4.1 Window and DPI (`Sdl3WindowSurface`)

| Contract | SDL3 |
|---|---|
| `Create(options)` | `SDL_Init(VIDEO | GAMEPAD)`; `SDL_CreateWindow(title, w, h, HIDDEN | HIGH_PIXEL_DENSITY | RESIZABLE?)`; the device then claims it (`SDL_ClaimWindowForGPUDevice`). `ExitOnEscape` is checked in the event pump |
| `Show(monitor)` | Moves to the monitor's usable bounds (`SDL_GetDisplayUsableBounds`). With `ScaleWithDpi`, multiplies the size by `SDL_GetDisplayContentScale`. Then `SDL_ShowWindow`, plus `SDL_MaximizeWindow` if asked. Returns `SDL_GetWindowDisplayScale` |
| `Sample()` | `Width`/`Height` from `SDL_GetWindowSize`; `RenderWidth`/`RenderHeight` from `SDL_GetWindowSizeInPixels` (on Windows these are equal: the 256×256 swapchain at 125 % confirmed it; on Wayland and macOS they differ); `ContentScale` from `SDL_GetWindowDisplayScale`; focus from `SDL_GetWindowFlags & INPUT_FOCUS`; monitor from `SDL_GetDisplayForWindow` |
| `Apply(request)` | `Windowed`: `SDL_SetWindowFullscreen(false)`. `Borderless`: `SDL_SetWindowFullscreenMode(null)` + `SDL_SetWindowFullscreen(true)` (desktop fullscreen). `Exclusive`: `SDL_GetClosestFullscreenDisplayMode` + `SDL_SetWindowFullscreenMode`. Size: `SDL_SetWindowSize`. Monitor: `SDL_SetWindowPosition(SDL_WINDOWPOS_CENTERED_DISPLAY(id))`. VSync goes to the device (2.8). Only what changed is applied |
| Monitors | `SDL_GetDisplays`, `SDL_GetDisplayName`, `SDL_GetCurrentDisplayMode` (w, h, `refresh_rate`) |
| `ShouldClose` | `SDL_EVENT_QUIT` / `SDL_EVENT_WINDOW_CLOSE_REQUESTED`, or Escape when `ExitOnEscape` |
| `SetTitle`, `Close` | `SDL_SetWindowTitle`; `SDL_DestroyWindow` + `SDL_Quit` (after the device is disposed) |
| `IPlatform.Now`/`Fps` | `SDL_GetTicksNS`; FPS averaged over 1 s, as raylib does |
| `PumpEvents` | `SDL_PollEvent` loop at the start of each frame. It feeds the input accumulator, window state and the close flag |

**DPI parity is the main risk here.** raylib and GLFW have their own rules for when sizes are logical or physical. P1 must compare (and Q1 re-checks) each sample's window size and mouse coordinates at 100 % and 150 % on Windows.

### 4.2 Input (`Sdl3Input : IPlatformInput`)

| Device | SDL3 |
|---|---|
| Keyboard | `SDL_GetKeyboardState` (by **scancode**, which is positional like GLFW's key codes). A static `Key` → `SDL_Scancode` table covers every `Key`, with a parity test that no `Key` is unmapped |
| Text | `SDL_StartTextInput(window)` at creation, which matches raylib's always-on character queue. `SDL_EVENT_TEXT_INPUT` UTF-8 is decoded to code points → `AddText`. `SDL_SetTextInputArea` is used for IME placement from the editor's focused field |
| Mouse | `SDL_GetMouseState` gives position and buttons. Delta is summed from `SDL_EVENT_MOUSE_MOTION.xrel/yrel`. Wheel: `SDL_EVENT_MOUSE_WHEEL`, summed, choosing the larger of x and y the way raylib's `GetMouseWheelMove` does. Buttons: Left 1, Middle 2, Right 3, X1 4, X2 5 → Yeti's `MouseButton` (raylib order) |
| Gamepads | `SDL_EVENT_GAMEPAD_ADDED/REMOVED` → `SDL_OpenGamepad` into the lowest free Yeti slot. Buttons by SDL's positional names: South/East/West/North → `RightFaceDown/Right/Left/Up`, D-pad → `LeftFace*`, shoulders → `*Trigger1`, Back/Guide/Start → `Middle*`, sticks → `*Thumb`. Axes ÷ 32767, triggers 0..1 (also mirrored to `*Trigger2` as raylib/GLFW do; check against `RaylibInputMapping`) |
| Touch | `SDL_EVENT_FINGER_DOWN/MOTION/UP`, normalized coordinates × window size, finger id → touch id. **Parity check:** raylib on desktop reports the mouse as touch point 0; decide in P1 whether SDL keeps that (`SDL_HINT_MOUSE_TOUCH_EVENTS`) so `readTouch` behaves the same |
| Clipboard | `SDL_SetClipboardText`/`SDL_GetClipboardText` (main thread; see the empty read-back in 1) |
| Cursor | `SDL_CreateSystemCursor` per `CursorShape`, cached, then `SDL_SetCursor`. Mapping: Arrow→DEFAULT, IBeam→TEXT, Crosshair→CROSSHAIR, PointingHand→POINTER, ResizeEW→EW_RESIZE, ResizeNS→NS_RESIZE, ResizeNWSE→NWSE_RESIZE, ResizeNESW→NESW_RESIZE, ResizeAll→MOVE, NotAllowed→NOT_ALLOWED |

The client adds the neutral `InputBackendPlugin` on every backend (D-073; `RaylibInputPlugin` and `ClientBackend.IsRaylib` were removed in M23a).

### 4.3 Audio: keep raylib's raudio (recommended)

`Sdl3Platform.Audio` returns the raylib backend's `RaylibAudio`. `Yeti.Backend.Sdl3` references `Yeti.Backend.Raylib` and reaches it through `InternalsVisibleTo`, so "only `Yeti.Backend.Raylib` references Raylib-cs" still holds.

**Why:**

- **It works.** Verified with no raylib window, next to an SDL window and a Vulkan device: the device opened, a sound played, and an image and a font decoded. raylib's GLFW code is in the DLL but never initialised (`InitWindow` is never called), so there is no second window, context or event hook.
- **SDL3 audio is a device and stream API with no mixer.** Matching `IAudioBackend` would mean writing in C#:
  - voices with volume, pan and pitch (resampling)
  - aliases
  - music streaming
  - the mixed-processor hook `Reverb` uses
  - **decoders:** SDL3 only loads WAV, and raudio also plays OGG/MP3/FLAC/XM/MOD through stb_vorbis/dr_*/jar_*, which would be new dependencies or ports

  That is thousands of lines with a parity risk, for nothing a player would hear.
- **Exact parity.** The goldens can't check audio. Keeping the same mixer and decoders removes the risk.

**Cost:**

- SDL3 games also load `raylib.dll`/`libraylib.so` (1.9/2.1 MB). D-073 Q2 already accepted this, since `Yeti.Client` depends on the raylib backend.
- On Linux, `libraylib.so` needs `libX11.so.6`. Desktop distributions have it, including Wayland sessions with XWayland libraries; a Wayland-only system without libX11 couldn't load it. Document this.

**Later**, if raylib is ever dropped entirely: SDL3 audio plus a C# mixer, with ports of the decoders. That would need new approvals, or an `SDL3_mixer` approval (zlib).

---

## 5. Importers

`Sdl3Importers : IAssetImporters`:

| Member | Source | New dependency? |
|---|---|---|
| `TryDecodeImage` | **Delegates to `RaylibImporters.TryDecodeImage`**: raylib's stb_image, CPU-only and worker-safe. The prototype verified it without a window. This gives the same pixels as the GL backend, for every extension `Textures` accepts (png, bmp, tga, jpg, gif, qoi, hdr, psd, pic, ppm, pgm) | No |
| `RasterizeFont` | **Delegates to `RaylibImporters.RasterizeFont`**: `LoadFontData` + `GenImageFontAtlas` (stb_truetype), CPU-only, verified without a window. Same atlas, same metrics, so the text goldens match | No |
| `DefaultFont` | **A C# port of raylib's built-in font** (the bit-packed glyph data and widths from `rtext.c`'s `LoadFontDefault`, zlib notice kept) with its `ShapesRect`, in `Yeti.Backend` so both backends can use it. Test: byte-equal to the atlas the raylib backend captures (`CaptureDefaultFont`), on the Windows box once, then a hash in the test | No |
| `GenerateMesh` | **C# ports** of `GenMeshCube`/`GenMeshPlane` (direct code) and `GenMeshSphere`/`GenMeshCylinder` (raylib calls par_shapes, MIT: port its parametric sphere and cylinder), in `Yeti.Backend`. Test: stream-equal to the raylib backend's output (hash snapshot) | No |
| `ImportModel` (glTF/GLB) | **SharpGLTF.Core**, reproducing raylib's `LoadGLTF`: one `MeshData` per primitive, node world transforms baked, u16 indices, colours to RGBA8, `JOINTS_0` u8×4 / `WEIGHTS_0`, the material maps (base colour texture + factor → map 0, metallic-roughness, normal, occlusion, emissive), embedded and external images decoded by the image path above and created on the device, the skin's joints → `BoneData` + bind pose, and bounds | Approved |
| `ImportModel` (OBJ) | **A C# OBJ/MTL reader** reproducing raylib's tinyobj path: triangulated fans, per-material meshes, `map_Kd` textures, side files through `AssetLoadContext` (`stagedPath` keeps working) | No |
| `ImportModel` (IQM, VOX, M3D) | **Not on SDL3 in M20.** These raise `InvalidDataException("… not supported on the SDL3 backend yet")`. No sample uses them (the samples' 3D assets are 2 GLBs) | Q6 |
| `ImportAnimations` | **SharpGLTF**, reproducing raylib's `LoadModelAnimationsGLTF`: 60 samples per second, linear/step/cubic channels, model-space poses per keyframe. **Parity test in CI with no GPU:** raylib's `LoadModelAnimations` is CPU-only, so the test compares both on `robot.glb` within 1e-5 | Approved |

**Parity for `ImportModel`:** raylib's `LoadModel` needs a GL context, so the reference is a snapshot. One run on the Windows box with the raylib backend writes per-mesh hashes (streams, indices, bounds, material maps, bones, bind pose) for both GLBs into `tests/…/Snapshots`, and the SDL3 importer's test compares against them.

**Image and font alternatives,** if the maintainer prefers SDL3 not to load raylib's decoders:

| Option | Covers | Approval |
|---|---|---|
| SDL3's built-in `SDL_LoadBMP`/`SDL_LoadPNG` (3.4) | BMP and PNG only (PNG verified) | Covered by SDL3 |
| The C# PNG decoder already in the repo (`tools/compare-shots/Png.cs`, 8-bit non-interlaced) | Some PNGs | None |
| `SDL3_image` (zlib; libpng/libjpeg/libwebp inside) | All the common formats, but different decoders, so the pixels may differ | **New** |
| `StbImageSharp` 2.30.16 / `StbTrueTypeSharp` 1.26.13 (MIT or Unlicense, C# ports of stb) | The same algorithms raylib uses | **New** |
| `SDL3_ttf` (FreeType + HarfBuzz) | Fonts, but a different rasteriser, so the text goldens break | **New** |

Recommendation: delegate to raylib in M20 (no approval, exact parity). Revisit only if a raylib-free SDL3 build becomes a goal.

---

## 6. Packaging and CI

### 6.1 Native binaries per RID

| Package | References |
|---|---|
| `Yeti.Backend.Sdl3` (new) | Yeti.Backend, **Yeti.Backend.Raylib** (raudio + decoders), SDL3-CS + `.Windows` + `.Linux`, Glslang.NET, Vortice.SpirvCross, SharpGLTF.Core. All of them `PrivateAssets="compile"` (AGENTS rule 2). Public surface: `Sdl3Backend.Create()` only |

**Footprint, publish for one RID:**

- win-x64: about **14 MB** (SDL3 2.75 + bindings 1.3 + glslang 7.46 + SPIRV-Cross 2.33 + SharpGLTF 0.54)
- linux-x64: about **29 MB** (SDL3 4.63 + glslang 19.3 + SPIRV-Cross 4.34 + managed), or 38 MB if SDL3-CS.Linux's three copies of the `.so` all ship

**RID-less builds** (`dotnet build`/`dotnet run` of a framework-dependent app) copy `runtimes/*/native` for **every** RID into `bin/`. Vortice.SpirvCross alone brings about 125 MB of Android natives; Glslang.NET about 72 MB across 6 RIDs. To keep that out of game and sample `bin/` folders:

- **Recommended:** `Yeti.Backend.Sdl3` ships a `buildTransitive` target. It removes `RuntimeTargetsCopyLocalItems`/`NativeCopyLocalItems` whose `RuntimeIdentifier` isn't win-x64 or linux-x64, plus the two extra `libSDL3.so.0*` copies. About 15 lines of MSBuild; samples and the template inherit it.
- **Alternatives:** use Silk.NET's SPIR-V Cross packages (lighter natives, heavier managed dependencies), or set `RuntimeIdentifier` in the samples' props.

**Headless rule:** `tools/check-headless.ps1` already rejects `Yeti.Backend*` in server projects, and that covers `Yeti.Backend.Sdl3`. `check-sdk-boundary.ps1` adds SDL3-CS, Glslang.NET, Vortice.* and SharpGLTF to the banned list for samples and games.

### 6.2 CI on Linux (no GPU)

**Recommendation:** run the real SDL3 device on Mesa's software Vulkan driver (**lavapipe**), headless through **SDL's offscreen video driver**.

- SDL 3.4 has `SDL_offscreenvulkan.c`, which creates surfaces with `VK_EXT_headless_surface`; lavapipe implements that extension.
- The Linux job sets `SDL_VIDEO_DRIVER=offscreen` and installs `mesa-vulkan-drivers` + `vulkan-validationlayers` from Ubuntu's apt.
  - These are CI tools, not shipped dependencies: Mesa is MIT, the Khronos validation layers are Apache-2.0. Q3 asks the maintainer to confirm that is fine.
  - No X server or Xvfb is needed.
- **What runs there:**
  1. the shader suite (S1's tests, no GPU)
  2. `DeviceSelfTest` on SDL3
  3. one sample per kind with `--smoke-frames N --backend sdl3`, captured
  4. the same steps with validation layers on (6.3)

  The captures are compared with **the same scenes on lavapipe from the previous green run** (an artifact), not with the Windows goldens. Software rasterisation differs from a GPU, so CI catches regressions while the maintainer's machine judges parity (7.2).
- **Not SwiftShader:** it isn't packaged in Ubuntu and would add a build step.
- **Recording only** stays as today for the renderer logic. It can't exercise the SDL3 translation.
- **Windows CI** builds both backends but doesn't run the GPU; hosted Windows runners have no Vulkan ICD.

### 6.3 Validation layers

- **Debug builds** create the device with `debug_mode = true`, which SDL turns into `VK_LAYER_KHRONOS_validation` when it is installed. "Validation layers not found" is only a warning.
- **This machine has no Vulkan SDK**, so the spike couldn't check the descriptor aliasing (2.6 #2), the pitch-0 defaults stream (2.5), the push size (2.7) or the `UBYTE4`→`uvec4` interface under validation. Those are G1's first checks.
- **CI** runs the lavapipe job with `VK_INSTANCE_LAYERS=VK_LAYER_KHRONOS_validation` and fails on any validation error. Messages arrive through SDL's log; the backend routes `SDL_SetLogOutputFunction` into the app log, and a test counts errors.
- **Developers on Windows** install the LunarG Vulkan SDK for Debug validation. It is a tool, not a dependency.

---

## 7. Work plan

### 7.1 Steps

Each step builds with 0 warnings, and only its own new or changed tests run (`dotnet test --filter`). Raylib stays the default throughout, so nothing in today's goldens changes until Q1.

| # | Step | Files (main) | Size | Depends on | ∥ |
|---|---|---|---:|---|---|
| T0 | **Skeleton and pins.** Pins in `Directory.Packages.props` (routed through the orchestrator to qa-engineer); `Yeti.Backend.Sdl3` csproj + `Sdl3Backend.Create()` + the RID-pruning `buildTransitive` target; `Yeti.slnx`; boundary/headless scripts. Contracts: `GpuConventions.FlipClipY`, `PlatformSource` for the SDL3 conventions, `WrapMain` negation, `#line` after injected text, `ShaderReflection` from explicit offsets | Directory.Packages.props, src/Yeti.Backend.Sdl3/*, Yeti.Backend/Gpu/{GpuTypes,ShaderPreprocessor,Uniforms}.cs, tools/check-*.ps1 | 400 | none | |
| S1 | **Shader toolchain.** `Sdl3ShaderCompiler` (Glslang.NET link + MapIO, SPIRV-Cross reflection, set/binding patching, unit → slot tables with aliasing, sampler-array split, the uvec4 bone rewrite, active ranges), the persistent cache, the seed tool `tools/sdl3-shader-seed` with `--verify`. Tests: all engine pairs and variants compile; blocks are shared; varyings match; terrain fits in 16 slots; the block-size limit; the cache round-trip. All run on Linux CI with no GPU | Yeti.Backend.Sdl3/Shaders/*, tools/sdl3-shader-seed/, tests/Yeti.Backend.Sdl3.Tests | 1,200 | T0 | ∥ P1, I1 |
| P1 | **Platform.** `Sdl3Platform`, `Sdl3WindowSurface` (create/show/DPI/modes/monitors/frame cap), `Sdl3Input` (scancode table, text, mouse, wheel, gamepads, touch), clipboard, cursors, `RaylibAudio` reuse, the SDL log → app log. Tests: the key/button mapping tables are complete; the gamepad mapping matches `RaylibInputMapping` semantics | Yeti.Backend.Sdl3/Platform/* | 1,000 | T0 | ∥ S1, I1 |
| I1 | **Importers.** `Sdl3Importers`; the shared C# default font and `GenMesh*` ports (in `Yeti.Backend`); SharpGLTF model and animation import; the OBJ reader. Tests: animation parity against raylib (CI, CPU-only), mesh, model and font snapshots | Yeti.Backend/Import/{DefaultFont,MeshGen}.cs, Yeti.Backend.Sdl3/Import/*, tests | 1,900 | T0 | ∥ S1, P1 |
| G1 | **GPU device.** `Sdl3GpuDevice`: creation, handles, buffers, textures (the D24 fallback), samplers, the load-time batch, the recording command list + replay, the transient ring, the pipeline cache + pre-warm, passes, the back buffer + MSAA + flipped present, `ClearRect` + fold, the unit table, uniform push, the defaults stream, copies, mipmaps, readback, debug groups. `DeviceSelfTest` passes on SDL3. Unit tests for the replay order (uploads hoisted, copies in place) on a fake SDL layer | Yeti.Backend.Sdl3/Gpu/* | 2,400 | S1 (compiler API), P1 (window) | |
| E1 | **Integration.** `--backend sdl3` in the samples' shared argument parsing (samples reference `Yeti.Backend.Sdl3`); the editor on SDL3 (ImGui platform: IME area, cursors, clipboard); screenshots via `Readback`; the Forest `--smoke-flow` on SDL3 | samples/*/Program.cs or WindowArgs, Yeti.Editor/ImGuiBackend (small), samples csproj | 400 | G1, I1 | |
| Q1 | **Proof and docs.** `tools/compare-shots --tolerance` (7.2); the Linux lavapipe + validation CI job; DocFX guides (choosing a backend, shader notes: `gl_InstanceID`, sampler arrays, the 16 KB uniform limit, raylib still required on Linux with libX11; packaging and RIDs); the D-074 addendum; `RaylibInputPlugin` `[Obsolete]` (D-073 4.3) | tools/compare-shots, .github/workflows, docs/guides, docs/DECISIONS.md | 700 | E1 | |

**Order:** `T0 → {S1 ∥ P1 ∥ I1} → G1 → E1 → Q1`. That is about 8,000 lines over 7 merges, and at most 3 worktrees at once (S1, P1 and I1 touch disjoint folders; I1's two shared files in `Yeti.Backend/Import` are new).

**Riskiest pieces**, from most to least risky:

1. **G1 replay correctness.** Hoisting uploads relies on `Validate`'s write-once rule. Run `RecordingDevice.Validate` over every sample's stream in the same CI job as the SDL3 smoke, so a violation shows up as a validation error rather than as wrong pixels.
2. **DPI and input parity (P1).** GLFW and SDL disagree on logical vs physical sizes on some platforms. Wheel units, the mouse delta in fullscreen, and touch emulation are all checked by hand once, at 100 % and 150 %.
3. **Importer parity (I1).** raylib's glTF quirks: node transform baking, material map slots, bind-pose space, cubic-spline sampling. Covered by the snapshot and parity tests, and visible in the robot goldens.
4. **Things the spike couldn't validate without layers:** descriptor aliasing, the pitch-0 defaults stream, `uvec4` from `UBYTE4`. Each has a fallback:
   - separate bindings for terrain, with normal maps sampled through the albedo units, if aliasing is rejected
   - a per-mesh constant stream filled with the GL default, if pitch 0 is rejected
   - widening bone indices to `Float4` on upload, if the `uvec4` interface is rejected
5. **Glslang.NET's upkeep.** If it breaks, the wrapper is 32 KB of P/Invoke over glslang's C API; Yeti can carry its own copy and build glslang natives in CI. Silk.NET.Shaderc is the second fallback, with the costs in 3.2.

### 7.2 Comparing goldens across backends

- **Same machine, same GPU, same scene, same frame:** `YETI_DEBUG_FIXED_DELTA` + `--smoke-frames`, the raylib capture against the SDL3 capture. The existing goldens (outside git, D-073 Q6) are the raylib side.
- **"Match" means all of:**
  1. at most **0.5 %** of pixels differ by more than **3 LSB** in any channel
  2. the mean absolute difference over all channels is **≤ 0.5 LSB**
  3. **no 8×8 block** has more than 25 % of its pixels over 3 LSB, which catches a missing object or a misplaced glyph that the global percentages would average away
  4. the maintainer looks at the diff PNG of every golden once, when M20 accepts it
- **Expected sources of difference**, recorded in `yeti-goldens/README.md` as known noise:
  - line rasterisation (Vulkan's rules for `Lines` are not GL's)
  - GLSL vs SPIR-V compiler floating-point contraction
  - a D24 → D32F fallback on GPUs without D24
  - MSAA sample positions
  - Not expected, given 2.1: anything that depends on Y, facing or depth range
- **`compare-shots --tolerance`** prints the three numbers and writes the diff image. Raylib-vs-raylib comparisons keep today's exact rule.
- **CI (lavapipe)** compares SDL3 against the previous green lavapipe capture with the same tolerance. It never compares against the Windows goldens.

### 7.3 Test-run policy (AGENTS.md)

- **Specialists:** `dotnet build Yeti.slnx` (0 warnings) plus their own new or changed tests with `--filter`. No goldens, smoke, bench or full suite per step.
- **Once per milestone, at integration (the Q1 hand-off):**
  - the full suite
  - `dotnet format --verify-no-changes`
  - the raylib goldens (unchanged)
  - the SDL3-vs-raylib golden comparison
  - the Forest `--smoke-flow` on both backends
  - `DeviceSelfTest` on both
  - the editor smoke on SDL3
  - one bench round, at most 8 interleaved pairs: Forest on raylib vs SDL3, on a quiet machine. Only to record numbers: **there is no gate for SDL3 in M20**
  - the validation-layer run (CI, plus one local run on the Windows box if the SDK is installed)
  - `dotnet pack`
- **Re-runs** only for a check that genuinely failed and was fixed. Known noise is recorded, never re-captured.

---

## 8. Open questions and decisions for the maintainer

| # | Question | Recommendation |
|---|---|---|
| Q1 | **Which SDL3 bindings:** `SDL3-CS` 3.4.20 (+ `.Windows`/`.Linux`; zlib; stable SDL 3.4.20 natives; one maintainer) or `ppy.SDL3-CS` 2026.1002.1 (MIT; osu!'s; natives from SDL main 3.5.0-dev; every RID in one 31 MB package)? Both are "SDL3 + C# bindings" | **SDL3-CS 3.4.20.** Stable SDL release natives and per-OS packages matter more for an engine than the bindings' style, which only the backend sees. ppy.SDL3-CS is the fallback; the spike ran the full test on its bindings and on SDL3-CS's 3.4.20 natives |
| Q2 | **Glslang.NET (the glslang C API) or shaderc (Silk.NET.Shaderc)?** shaderc is Apache-2.0 and built on glslang + SPIRV-Tools, but it is a separate library with `Silk.NET.Core` as a dependency, so it isn't clearly covered by "glslang" | **Glslang.NET 1.2.0.** It is glslang itself (covered by the approval), and program linking gives the shared uniform block and name-matched varyings (3.2). Accept the upkeep risk, with the vendoring fallback (7.1 risk 5). Approve shaderc only if Glslang.NET fails in S1 |
| Q3 | **Sub-dependencies and CI tools.** Are these covered by the approvals? (a) `Vortice.SPIRV` 1.0.7, the managed SPIR-V enums/types (MIT) that `Vortice.SpirvCross` depends on; (b) Mesa lavapipe and the Khronos validation layers, installed by CI from apt, not shipped | **Yes to both:** (a) is part of the SPIRV-Cross bindings; (b) are CI tools like the .NET SDK, not shipped dependencies. If (a) isn't acceptable: `Silk.NET.SPIRV.Cross` (brings `Silk.NET.Core` + `Silk.NET.SPIRV`, the same question), or a 300-line C# SPIR-V reflector with no package |
| Q4 | **Conventions:** keep GL's framebuffer layout on SDL3 (negate clip Y, invert the front face, present with a flipped blit), correcting D-073/D-074's "SDL3: OffscreenFlipY false, top-left FragCoord"? | **Yes** (2.1). No C# changes, the GL `yeti_platform.glsl`, user shaders with raw `gl_FragCoord` keep working (D-073 Q8 closes), and goldens can be compared directly. The cost is one blit per frame |
| Q5 | **Shader build:** run-time compile with a persistent per-user cache, plus a checked-in, CI-verified seed for the engine's default programs, instead of an MSBuild compile step? | **Yes** (3.3). Light limits are game settings, so the compiler ships anyway, and the seed removes the first-launch cost of the common programs |
| Q6 | **Model formats on SDL3:** glTF/GLB and OBJ in M20; IQM, VOX and M3D (raylib-only today) fail with a clear message | **Yes.** No sample uses them; add them later if a game asks |
| Q7 | **Audio, images and fonts on SDL3:** keep raylib's raudio and stb decoders (loads `raylib.dll`; Linux needs `libX11.so.6`), or go raylib-free (SDL3 audio + a mixer, plus `SDL3_image`/`StbImageSharp`/`StbTrueTypeSharp`: new approvals)? | **Keep raylib** for M20: verified working, exact parity, no new approvals. A raylib-free SDL3 build is a later milestone |
| Q8 | **Uniform block limit:** a program's uniforms must fit in 16 KB on SDL3 (Vulkan's guaranteed minimum) | **Accept.** lit at the maximum light limits is 11.4 KB. Document the limit in the custom-shader guide |
| Q9 | **RID pruning:** `Yeti.Backend.Sdl3` ships a `buildTransitive` target that keeps only the win-x64 and linux-x64 natives in `bin/` | **Yes** (6.1). Without it, every RID-less build carries about 200 MB of natives for other platforms |
| Q10 | **CI:** a Linux job running SDL3 on lavapipe with validation layers, and captures compared run to run (not with the Windows goldens) | **Yes** (6.2). The maintainer's machine stays the reference for cross-backend parity |

### Proposed D-074 addendum (for the orchestrator)

**Addendum (M20 design spike):**

- **Packages:**
  - `SDL3-CS` 3.4.20 + `SDL3-CS.Windows`/`.Linux` 3.4.20 (stable SDL 3.4.20)
  - `Glslang.NET` 1.2.0
  - `Vortice.SpirvCross` 1.7.0 (+ `Vortice.SPIRV` 1.0.7)
  - `SharpGLTF.Core` 1.0.7
  - A `buildTransitive` target prunes natives to win-x64 and linux-x64.
- **Conventions (corrects the carried D-073 items):** SDL3 keeps GL's framebuffer layout.
  - Vertex shaders negate clip Y and get the z fix-up.
  - Pipelines invert the front face.
  - The window renders to a back buffer that is blitted to the swapchain with a vertical flip.
  - `GpuConventions` on SDL3 is `(OffscreenFlipY true, ClipDepthZeroToOne true, FragCoordOriginTopLeft false, FlipClipY true)`; `yeti_platform.glsl` is GL's; raw `gl_FragCoord` works.
- **Shaders:**
  - Both stages are linked in one glslang program (relaxed rules), giving one std140 block shared by both stages (vertex set 1 / fragment set 3, slot 0) and name-matched varyings.
  - Samplers bind by logical unit, ascending per stage; units shared by several samplers alias one binding; sampler arrays are split.
  - `UByte4`/`UShort4` inputs are `uvec4` with a widening macro.
  - Uniform blocks are capped at 16 KB.
  - Compiled at run time with a persistent cache, plus a checked-in, CI-verified seed of the engine's default programs.
- **Device:**
  - Commands are recorded and replayed at `EndFrame`: uploads and the transient ring in one leading copy pass; copies, mipmaps and readbacks in place.
  - Load-time uploads are batched into their own command buffer.
  - `ClearRect` is a clear-quad pipeline (colour in fragment slot 1), folded into the load op when it covers the target at the start of a pass.
  - Per-instance streams are offset by `firstInstance`, and SDL gets `first_instance = 0`, so `gl_InstanceID` matches GL.
  - No timestamps.
- **Platform and importers:**
  - SDL3 window and input.
  - Audio, images and fonts stay on raylib's CPU code through `Yeti.Backend.Raylib`.
  - glTF and animations through SharpGLTF, OBJ in C#.
  - The default font and primitive meshes are C# ports, shared in `Yeti.Backend`.
- **Proof:**
  - goldens on the same machine within: ≤ 0.5 % of pixels over 3 LSB, mean ≤ 0.5 LSB, no 8×8 block over 25 %
  - a Linux CI job on lavapipe with validation layers, compared run to run
