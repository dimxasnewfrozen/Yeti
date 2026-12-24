# M19 design: render and platform backend abstraction

Status: **implemented** (D-073, PR #8, merged 2026-12-19). Originally the M19 design spike; kept as the design record. Author: client-engineer. Date: 2026-12-19.

**Goal.** Move every raylib/rlgl/OpenGL call in `Yeti.Client` and `Yeti.Editor` behind internal interfaces, so that M20 can add an SDL3 GPU backend (Vulkan first) without forking the renderers. Two hard constraints:

- **No public API change for games.** At most, additive members.
- **No visual change.** Proven with golden screenshots, the Forest `--smoke-flow` and a bench.

**Recommendation in one paragraph.** Use three layers:

1. A low-level, internal **GPU device** shaped like SDL3 GPU and other modern APIs: handles, immutable pipeline descriptions, render passes, uniform blocks pushed per draw, and a per-frame transient ring. Its first implementation is OpenGL 3.3 through rlgl, plus a small GL function table.
2. **Platform services**: window and surface, input source, clipboard, cursor, time and audio.
3. CPU **asset importers**, kept apart from GPU upload. This is already half true, because loaders decode on workers and upload on the main thread.

Yeti's own 2D/3D batchers replace raylib's immediate drawing. Shaders stay GLSL 330 in M19. M19 adds the conventions (explicit attribute locations, logical texture units, a `yeti_platform.glsl` include for every Y/depth convention, and uniforms addressed by name through a reflected block) that let M20 compile the same GLSL to SPIR-V with glslang's relaxed Vulkan rules.

Packaging:

- `Yeti.Backend` holds the internal contracts plus one public opaque type.
- `Yeti.Backend.Raylib` holds today's code.
- `Yeti.Client` keeps its name and every public type, and references the raylib backend as the default, so games, templates and samples don't change.

---

## 1. Inventory: what raylib does for Yeti today

**Method.** I grepped `src/Yeti.Client` and `src/Yeti.Editor` for calls through `Raylib.`, `Rl.` (the alias in the audio files), `Rlgl.` and `rlImGui.`:

- **Calls:** 953 call sites in 51 files, 247 distinct `Class.Method` names. `Yeti.Client` has 933 sites in 47 files; `Yeti.Editor` has 20 sites in 4 files.
- **Type-only imports:** four more files import `Raylib_cs` for its types only: `Cameras.cs`, `Scatter.cs`, `TileMap2DKind.cs` and `Editor/Tiles/TileEditor.cs`.
- **Why these counts are higher than the brief's** (892 sites / 204 APIs): the brief's figures did not count the `Rl.` alias calls, the editor files, or `Raylib.X` and `Rlgl.X` with the same method name as separate APIs.

Three raw-GL helpers reach past rlgl through `Rlgl.GetProcAddress`:

- `GlSamplers`: `glGenSamplers` and `glBindSampler`
- `GlLimits`: `glGetIntegerv`
- `RenderProfiling`: `glQueryCounter` and `glGetQueryObjectui64v`

### 1.1 By group

| Group | Sites | Files | APIs | Where (sites) |
|---|---:|---:|---:|---|
| **Platform:** window, monitors, DPI, frame, input, clipboard, timing, file callbacks | 85 | 12 | 52 | Window 40, RaylibInputPlugin 14, RaylibRunner 10, DisplayScale 7 (plus Win32 `GetDpiForWindow` on the HWND), RaylibFiles 4, RenderTargets 3, editor LevelTools 2 (clipboard), DebugOverlay 1 (`GetFPS`), others 1 each |
| **Audio:** device, sounds and aliases, music streams, waves, mixed-audio processor | 53 | 4 | 33 | Audio 29, AudioAssets 17, RaylibRunner 4, Reverb 3 (`AttachAudioMixedProcessor`) |
| **Asset decoding:** images, fonts, glTF/OBJ, animations, mesh generation, raylib-owned native memory | 57 | 16 | 22 | Animator 12 (`MemAlloc`/`MemFree` and `UpdateModelAnimation` for the CPU-skinning copy), Meshes 9 (`GenMesh*`, bounds), Fonts 6 (`LoadFontData`, `GenImageFontAtlas`), Textures 5 (`LoadImageFromMemory`), ModelAnimations 3, Models 3 (`LoadModel`), MeshRaycast 2 (`GetRayCollisionMesh`), RaylibRunner 3 (screenshot: `LoadImageFromScreen` and `ExportImage`), others |
| **GPU: textures and samplers** | 87 | 18 | 17 | TerrainKind 21, GpuSkinning 8 (bone texture: `Rlgl.LoadTexture` and `UpdateTexture`, RGBA32F), Textures 7, RenderTargets 6, SkyRenderer 6, Instancing 5, others. Also `GlSamplers` (raw GL) |
| **GPU: meshes, VBOs, VAOs, vertex attributes** | 58 | 10 | 19 | Instancing 19 (instance VBO, attribute divisors), TerrainKind 12 (own VAO and EBO), GpuSkinning 9 (bone index and weight VBOs at locations 6/7), Meshes 6 (`UploadMesh`, `UpdateMeshBuffer`), others |
| **GPU: shaders and uniforms** | 297 | 12 | 15 | PostProcessing 111, TerrainKind 46, Impostors 32, DepthShaders 25, DecalRenderer 21, Instancing 16, Shaders 14, LitShader 13, SkyRenderer 10, RenderPass 6. Mostly `GetShaderLocation` (92) and `SetShaderValue*` (88) |
| **GPU: framebuffers and depth** | 45 | 7 | 11 | DecalRenderer 12 (depth copy with `BlitFramebuffer`), RenderTargets 11 (RGBA8/RGBA16F with a depth texture or renderbuffer), Impostors 6 (atlas bake), PostProcessing 6, ShadowMap 6 (depth-texture atlases), Renderer3D 2, AssetInspector 2 |
| **Draw calls (3D)** | 18 | 11 | 5 | `DrawMesh` (14, in 9 files), `DrawModelEx` (editor preview), `DrawVertexArrayElements[Instanced]` (Instancing, TerrainKind) |
| **Pipeline state and matrix stack** | 133 | 19 | 35 | Renderer3D 32, Impostors 15, RenderTargets 15, ParticleKinds 10, PostProcessing 9, Trails 9, DecalRenderer 8, SkyRenderer 8. Includes `DrawRenderBatchActive` (30 flushes), the rlgl matrix stack (`MatrixMode`, `MultMatrixf`, `Push`/`PopMatrix`), depth test/mask, culling, blend, scissor, viewport, scissored clears, `BeginMode2D`/`3D` |
| **Immediate drawing** | 104 | 13 | 27 | UiRender 27, RichText 15 (own glyph quads through `rlBegin`), Draw 14, ParticleKinds 11, Trails 11, RenderPass 8, SkyRenderer 7, SpriteTextKinds 3, ShapeKinds 2, TileLayerKind 1. Shapes, `DrawTexturePro`, `DrawText*`, `MeasureTextEx`, `rlBegin`/`rlVertex` |
| **GPU timers and raw GL** | 5 | 3 | 2 | `GetProcAddress` and `GetVersion` in RenderProfiling, GlSamplers and GlLimits |
| **Editor ImGui** (rlImGui-cs) | 11 | 3 | 9 | DebugOverlayPlugin 4 (`Setup`/`Begin`/`End`/`Shutdown`), UiScaling 4 (`ReloadFonts`, Font Awesome), AssetInspector 3 (`Image*`). TileEditor and TileMapPanel also pass GL texture ids to `ImDrawList.AddImage` |
| **Total** | **953** | **51** | **247** | |

### 1.2 Hidden couplings the abstraction must account for

1. **rlgl's implicit state.**
   - `DrawMesh` reads rlgl's modelview and projection stack, and sets `mvp`, `matModel`, `matView`, `matProjection`, `matNormal` and `colDiffuse`, plus the material-map textures, through `shader.locs`.
   - The 2D batch is flushed by hand (`DrawRenderBatchActive`, 30 sites) wherever Yeti touches GL directly.
   - Replacing `DrawMesh` therefore means setting the same uniforms explicitly (see 2.6).
2. **Clears are scissored to the camera viewport** (`Renderer3D`: color+depth, or depth only through `ColorMask`). SDL3 render passes clear the whole attachment, so the device needs a `ClearRect` that draws a quad.
3. **Y-flip off-screen.** `RenderSurface` flips the projection's Y for framebuffers so that row 0 is the top. This flips the winding: 3D culls front faces, 2D disables culling, and `flipFacing` is set. Convention-sensitive shader sites:
   - `yeti_lighting.glsl`: lines 99–104 (`flipFacing`), 127, 225 and 246 (NDC to atlas UV)
   - `ssao.frag:61`
   - `decal.frag:25-26` (`gl_FragCoord`)
4. **Depth range.** All projections come from `CameraView.GlPerspective`/`GlOrthographic` (GL clip space, z in −1..1). This includes the shadow cascades and the spot and point shadows in `ShadowMap`. The public `RenderPass.Projection` is documented as "OpenGL clip space".
5. **Texture units and attribute locations are a public contract.** The documented shader interface (`Components3D.cs` ~600–650) fixes:
   - units: 0 is albedo, 1–4 are `MaterialUniforms` textures, 5–12 are free, 13 is bones, 14 is the directional shadow atlas and 15 is the spot/point shadow atlas
   - attribute locations: raylib's 0–7, `instanceTransform` at 10, `instanceColor` at 14, `instanceBoneOffset` at 15
   - loose uniforms by name: `viewPos`, `dirColor[]` and so on
6. **Per-frame GPU writes in the middle of the frame.**
   - the bone texture (`GpuSkinning.Upload`, once per frame)
   - the instance VBO (`Instancing`, once per instanced draw, at a growing offset)
   - CPU-skinned meshes (`UpdateMeshBuffer`, once per frame)

   SDL3 forbids uploads inside a render pass.
7. **Readbacks.** The only one is screenshots (`LoadImageFromScreen`). The GPU timers are already asynchronous, with a ring of frames.
8. **Model loading needs a GL context.** raylib's `LoadModel` (cgltf/tinyobj) uploads the meshes and textures itself, and the material textures exist only on the GPU after that. Images (`LoadImageFromMemory`), fonts (`LoadFontData` and `GenImageFontAtlas`), waves and music, and `LoadModelAnimations` are CPU-only and work without a window.
9. **Font atlases.** raylib uploads grey+alpha atlases as GL `RG8` with a swizzle. SDL3 has no swizzle, so atlases should expand to RGBA8 on upload. The pixels sampled are identical.

---

## 2. The abstraction's shape

### 2.1 Layers

```
 Yeti.Client (renderers, public API: unchanged)
   ├─ Batch2D / Batch3D / TextRenderer / MeshDraw / ImGuiRenderer (in Yeti.Editor)   ← Yeti code, on top of the device
   │
 Yeti.Backend (internal contracts, one public opaque type)
   ├─ (a) IGpuDevice + ICommandList        GPU resources, passes, pipelines, draws, uploads, readback, timers
   ├─ (b) IPlatform                         window/surface, IInputSource, clipboard, cursor, time, IAudioBackend
   └─ (c) IImageDecoder, IFontRasterizer, IModelImporter, IAnimationImporter    CPU-only, worker-thread safe
 Yeti.Backend.Raylib  (M19)   raylib window/GLFW + rlgl/GL 3.3 device + raudio + raylib/cgltf/stb importers
 Yeti.Backend.Sdl3    (M20)   SDL3 window/input + SDL GPU (Vulkan) + raylib raudio + C# glTF importer
 Yeti.Backend (tests) RecordingDevice + NullPlatform + SilentAudio
```

**Why three layers:**

- **(a) is the hard part, and it is what M20 replaces.** Shaping it like SDL3 GPU, with immutable pipelines, explicit passes, per-draw uniform pushes and no uploads inside passes, makes the GL implementation slightly more work. In exchange, the M20 backend is a thin translation rather than a rewrite. Shaping it like GL would push every SDL3 constraint into the M20 renderers.
- **(b) is small and separable.** SDL3 replaces the window, input and clipboard. Audio stays on raylib's raudio in M20, because raudio works without a raylib window. That keeps M20's scope to graphics plus window.
- **(c) already exists in practice.** `LoadOnWorker` decodes and `FinishOnMainThread` uploads. Making it explicit removes the last place where decoding needs a GL context (`LoadModel`).

**Threading rule (unchanged):** device, platform and audio calls happen on the main thread only. Decoders may run on workers.

### 2.2 Handles and lifetime

```csharp
namespace Yeti.Backend;

// 32-bit index + generation into a backend-owned slot table. Default = invalid. Debug builds assert the generation.
internal readonly record struct GpuBuffer(uint Value);
internal readonly record struct GpuTexture(uint Value);
internal readonly record struct GpuSampler(uint Value);
internal readonly record struct GpuShader(uint Value);     // linked program: vertex + fragment + reflection
internal readonly record struct GpuPipeline(uint Value);   // cached by PipelineDesc value
internal readonly record struct BufferSlice(GpuBuffer Buffer, int Offset, int Size);
```

- **`Destroy*` invalidates the handle at once,** and the backend frees the object later, once no frame in flight uses it:
  - **GL:** it deletes at the end of the frame. That is safe because GL orders the work itself, and it matches what the code does today.
  - **SDL3:** it calls `SDL_ReleaseGPU*`, and SDL already defers the release until the command buffers that use the object have completed.
- **Hot reload** replaces the handle inside the asset, and the old handle is destroyed after the frame.
- **Public handles** (`Texture`, `Mesh`, `Model`, `Shader`, `Font`, `RenderTarget`) stay as they are: asset ids, which are already opaque. Internally, `RlTexture Native` and similar fields become `GpuTexture` and the other device handles.

### 2.3 (a) GPU device

```csharp
internal interface IGpuDevice : IDisposable
{
    GpuCaps Caps { get; }                 // MaxTextureSize, MaxMsaa, TimestampQueries, SamplerObjects, FramesInFlight
    GpuConventions Conventions { get; }   // see 2.5
    GpuTexture White { get; }             // replaces rlGetTextureIdDefault
    TextureFormat SwapchainFormat { get; }

    GpuBuffer CreateBuffer(in BufferDesc desc, ReadOnlySpan<byte> initial = default);   // Vertex | Index | Uniform; Static | Dynamic
    GpuTexture CreateTexture(in TextureDesc desc);         // 2D; RGBA8, RGBA16F, RGBA32F, R32F, R8, Depth24/Depth32F; RenderTarget | Sampled; mips; samples
    GpuSampler GetSampler(in SamplerDesc desc);            // cached: filter, mip filter, wrap U/V, compare
    ShaderResult CreateShader(in ShaderDesc desc);         // returns handle + reflection, or the compile/link log
    GpuPipeline GetPipeline(in PipelineDesc desc);         // cached by value; GL: a state block; SDL3: SDL_GPUGraphicsPipeline
    void Destroy(GpuBuffer b); void Destroy(GpuTexture t); void Destroy(GpuShader s);

    ICommandList BeginFrame(int width, int height);        // acquires the swapchain image; null when minimized
    void EndFrame(ICommandList cmd);                       // submits and presents; completes due readbacks and timers
    void CollectIdle();                                    // M21: a frame with no BeginFrame (minimized) still frees what the GPU is done with
}

internal interface ICommandList
{
    // Uploads: only outside render passes (the recording device asserts this). One write per region per frame
    // before it is read; otherwise use Transient().
    void UpdateBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data);
    void UpdateTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels);  // rows top-down
    void GenerateMipmaps(GpuTexture texture);
    void CopyTexture(in TextureCopy copy);                 // color or depth; replaces BlitFramebuffer (decal depth copy)

    // Per-frame ring (vertex, index, instance data): valid until EndFrame. Allowed inside a pass, because the
    // ring is CPU-visible: GL orphans or maps it, and SDL3 copies the whole ring in one copy pass at the start of the frame.
    BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data);

    void BeginRenderPass(in RenderPassDesc pass);          // up to 4 colour targets (or the swapchain) + depth; load/store/clear; MSAA resolve
    void EndRenderPass();
    void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1);
    void SetScissor(in RectI? scissor);
    void ClearRect(in RectI rect, Color? color, float? depth);   // GL: scissor + glClear; SDL3: a built-in clear-quad pipeline

    void BindPipeline(GpuPipeline pipeline);
    void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers);
    void BindIndexBuffer(BufferSlice buffer, IndexFormat format);   // UInt16 | UInt32
    void BindTextures(ReadOnlySpan<TextureBinding> textures);       // (logical unit, texture, sampler)
    void PushUniforms(UniformBlock block);                          // see 2.4
    void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0);
    void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0);

    void Readback(GpuTexture source /* default = swapchain */, Action<ImageData> done);   // async: next frame or later
    void Timestamp(int query);                                      // no-op when !Caps.TimestampQueries; results arrive via EndFrame
    void PushDebugGroup(string name); void PopDebugGroup();         // RenderDoc labels
}

internal readonly record struct PipelineDesc(
    GpuShader Shader, VertexLayout Layout, Primitive Primitive,      // Triangles | Lines | Points
    BlendState Blend, DepthState Depth, CullMode Cull, bool FrontCcw, ColorMask ColorWrite,
    TargetFormats Targets, int SampleCount);
// BlendState: None | Alpha | Additive | Multiply | custom (src/dst per RGB and per alpha)
// DepthState: test on/off, write on/off, compare (Less, LessEqual, Always)
// VertexLayout: up to 8 streams (non-interleaved like raylib's Mesh, or interleaved) × (location, format, offset), per-vertex or per-instance
```

**Command buffer or immediate.**

- **The contract is record-then-submit.** Callers record into `ICommandList` and `EndFrame` submits.
- **GL executes each call as it is recorded.** Rendering order is identical to today's, and nothing in the GL backend is deferred except destruction.
- **The SDL3 backend records into a compact struct list** and replays it at `EndFrame`, in this order:
  1. one copy pass for the transient ring and every `UpdateBuffer`/`UpdateTexture`/`GenerateMipmaps`
  2. the render passes in order
  3. readbacks
- **One rule keeps the replay legal:** a region is written once before it is read in a frame. `Instancing` already writes at a growing offset, and the bone texture and CPU-skinned meshes are written once per frame. The `RecordingDevice` checks this rule in CI against the GL path, so M20 inherits renderers that already obey it.

**Pipeline objects or GL state.**

- The renderers ask for a `GpuPipeline` per distinct state and bind it.
- **GL:** the pipeline is a small state block applied with diffing: blend function, depth func/test/mask, culling, color mask, program, and a VAO looked up by (layout, bound buffers) in a cache. The ad-hoc `Enable`/`Disable` calls (133 sites) disappear into it.
- **SDL3:** a pipeline is created per key, then cached. Common keys are pre-warmed at startup, and a disk cache can follow later.
- **The off-screen winding flip goes into the key:** `Cull = Front` when `Conventions.OffscreenFlipY && offscreen`. This keeps today's `Renderer3D` rule.

### 2.4 Uniforms: one model for `glUniform` and constant buffers

The renderers set about 180 uniforms by name today, and so do games (`RenderPass.SetUniform(shader, name, ...)`, `MaterialUniforms`, `PostEffect` uniforms). The device exposes **one uniform block per program, addressed by member name.** The backend supplies the layout.

```csharp
internal sealed class ShaderReflection
{
    public IReadOnlyList<UniformMember> Members;      // name, type (float..mat4, int, ivec), array length, std140 offset
    public int BlockSize;
    public IReadOnlyList<TextureSlot> Textures;       // name, logical unit (0..15), stage(s)
    public IReadOnlyList<VertexInput> Inputs;         // name, location
    public int Find(string name);                     // member index or -1; cached by callers (as locations are today)
}

internal ref struct UniformWriter   // over a stackalloc'd or pooled byte block, per draw or per pass
{
    public void Set(int member, float v); public void Set(int member, in Vector3 v); public void Set(int member, in Matrix4x4 m);
    public void SetArray(int member, ReadOnlySpan<Vector3> v); /* ... */
    public UniformBlock Done();       // (shader, bytes, dirty mask)
}
```

- **GL (M19):** the reflection comes from `glGetActiveUniform`, with std140-like offsets assigned in declaration order. `PushUniforms` compares the block with the last copy applied to that program and issues `glUniform*` for the changed members only. This keeps today's "set only what changed" cost.
- **SDL3 (M20):** glslang's relaxed Vulkan rules (see 3.2) gather a stage's loose uniforms into one default uniform block per stage. SPIRV-Cross reflection supplies the real offsets, and the backend pre-computes a scatter map from the program block to the vertex and fragment blocks. It then calls `SDL_PushGPUVertexUniformData(slot 0)` and `SDL_PushGPUFragmentUniformData(slot 0)`.
- **Later optimisation:** lights and fog could move into a shared `YetiFrame` block in slot 1 (std140, written once per pass). Keep it out of M19 and the first version of M20, because user shaders declare these uniforms loose.

### 2.5 Conventions: Y-flip, depth range, origin

```csharp
internal readonly record struct GpuConventions(
    bool OffscreenFlipY,          // GL: true (today's RenderSurface flip). SDL3: false (row 0 is already the top)
    bool ClipDepthZeroToOne,      // GL: false. SDL3: true; vertex shaders get a z fixup (below)
    bool FragCoordOriginTopLeft); // GL: false. SDL3: true
```

- **C# keeps GL clip space everywhere,** so `RenderPass.Projection` is unchanged and the cascade and shadow math is untouched.
- **Depth fixup for SDL3.** The shader build appends `gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;` to every vertex shader. The preprocessor renames the user's `main` and wraps it.
  - This is exactly the mapping GL's default `glDepthRange(0,1)` applies, so **depth buffers hold the same values on both backends.**
  - Shadow comparisons, SSAO linearisation and the decal depth reads need no change.
- **Y conventions.** M19 adds `yeti_platform.glsl`, with `yetiNdcToUv(vec2)`, `yetiFragCoord()` (lower-left origin) and `yetiFrontFacing()`.
  - M19 routes the 6 convention-sensitive sites in 1.2 #3 through these helpers. The GL definitions are today's expressions, so nothing changes visually.
  - M20 supplies the SDL3 definitions from `GpuConventions`.
  - `flipFacing` stays as a uniform, so user shaders that read it keep working. SDL3 sets it to 0.

### 2.6 Draws on top of the device (Yeti code, backend-agnostic)

| Today | After |
|---|---|
| `DrawMesh(mesh, material, transform)` | `MeshDraw.Draw(cmd, in MeshGpu, in DrawUniforms, transform)`: binds the mesh's streams, sets `mvp`, `matModel`, `matView`, `matProjection`, `matNormal` (`transpose(inverse(model))`) and `colDiffuse` the way raylib does, binds `texture0` and units 1–4, then `DrawIndexed` |
| rlgl matrix stack (`MatrixMode`, `MultMatrixf`, `Push`/`Pop`, `Translatef`/`Rotatef`) | an explicit `ViewState { View, Projection, Offscreen }` per camera pass. The batchers take a model transform per call |
| `DrawTexturePro`, shapes, `DrawText*`, `rlBegin` (104 sites) | **`Batch2D`**: vertex = position (vec3), uv, RGBA8 color, matching raylib's default shader inputs. It flushes on a texture, shader, blend or scissor change, or when full, writing into `Transient` slices. Shapes are tessellated exactly as raylib's `rshapes` does (same segment counts: `DrawCircleV` 36, `DrawRing` 48 as called, and so on). raylib is zlib-licensed, so the ports keep its notice |
| text (`DrawTextEx`, `DrawTextPro`, `DrawTextCodepoint`, `MeasureTextEx`, RichText's quads) | **`TextRenderer`** on `Batch2D`: a line-for-line port of raylib's glyph-quad math (`recs`, `offsetX/Y`, `advanceX`, padding, `scale = size / baseSize`, spacing). RichText's italic quads go straight into `Batch2D` |
| 3D debug (`DrawCubeV`, `DrawSphereEx`, `DrawGrid`, `DrawLine3D`), trails, billboards | **`Batch3D`**: the same batcher with 3D positions, tessellated as raylib's `rmodels` does |
| `DrawRenderBatchActive` (30 flushes) | `Batch2D.Flush()` where a flush is needed. Most of the 30 go away |
| `BeginTextureMode`/`EndTextureMode` | `BeginRenderPass(target, LoadOp.Load or Clear)` / `EndRenderPass()`. The window pass resumes with `LoadOp.Load` |
| `rlImGui` | `ImGuiRenderer` in `Yeti.Editor` (see 4.4) |

Pipelines used by the batchers are keyed by (shader, blend, culling or none, target formats). The default 2D and 3D shaders are raylib's default shader, which is GLSL 330 and becomes an embedded `yeti_default.vert/.frag`, so the output is the same.

### 2.7 (b) Platform services

```csharp
internal interface IPlatform : IDisposable
{
    IWindowSurface Window { get; }
    IInputSource Input { get; }
    IAudioBackend Audio { get; }                       // SilentAudio when no device, or YETI_DEBUG_NO_AUDIO=1
    string? GetClipboard(); void SetClipboard(string text);
    void SetCursor(CursorShape shape);                 // ImGui needs this; rlImGui did it inside raylib before
    double Now { get; }                                // monotonic seconds; the runner computes frame delta
    void PumpEvents();
    IGpuDevice CreateDevice(in DeviceOptions options); // after the window exists: GL context, or SDL3 claim-window
}

internal interface IWindowSurface
{
    void Create(in WindowOptions options);             // title, logical size, resizable, vsync, msaa, hidden-until-placed
    WindowSample Sample();                             // screen and render size, content scale, focus, close requested, current monitor
    void Apply(in WindowRequest request);              // size, fullscreen mode, vsync, fps cap, monitor, title, maximize
    IReadOnlyList<MonitorInfo> Monitors { get; }       // MonitorInfo is the existing public record
}

internal interface IInputSource { void Poll(InputDevices devices); }   // today's PollRaylibInputSystem body, moved

internal interface IAudioBackend                       // 1:1 with what Audio.cs uses from raudio, on opaque ids
{
    bool Ready { get; }
    AudioClip LoadClip(ReadOnlySpan<byte> encoded, string extension);  AudioVoice CreateVoice(AudioClip clip);
    void Play(AudioVoice v); void Stop(AudioVoice v); void Pause(AudioVoice v); void Resume(AudioVoice v); bool IsPlaying(AudioVoice v);
    void SetVoice(AudioVoice v, float volume, float pan, float pitch);
    AudioStream OpenStream(byte[] encoded, string extension); void Update(AudioStream s); /* play/stop/pause/volume/time */
    void SetSend(AudioVoice v, float level);           // M21: feeds the send bus (raylib: a per-voice stream-processor tap)
    unsafe void AttachSendProcessor(delegate* unmanaged[Cdecl]<float*, float*, uint, void> process);   // Reverb: (send, mix, frames)
    void Release(AudioClip c); void Release(AudioVoice v); void Release(AudioStream s);
}
```

- **The runner becomes `ClientRunner`,** which is backend-agnostic: the loop, `CloseEdge` and the screenshot queue. It is the same frame order as `RaylibRunner`, driven by `IPlatform`.
- **`DisplayScale`'s Win32 `GetDpiForWindow` call** moves into the raylib platform. SDL3 has `SDL_GetWindowDisplayScale`.
- **`RaylibFiles`,** which routes raylib's file reads through the `AssetLoadContext`, becomes a detail of the raylib importers.

### 2.8 (c) CPU asset importers

```csharp
internal interface IImageDecoder { bool TryDecode(ReadOnlySpan<byte> data, string ext, out ImageData image, out string? error); }  // RGBA8/R8/RGBA16F/RGBA32F, rows top-down
internal interface IFontRasterizer { FontData Rasterize(ReadOnlySpan<byte> ttf, in FontRequest request); }   // glyph metrics + recs + atlas ImageData (raylib's layout and padding)
internal interface IModelImporter { ImportedModel Import(AssetLoadContext context); }   // MeshData[] (CPU streams, u16/u32 indices, bounds), materials, skeleton, bind pose
internal interface IAnimationImporter { ImportedClips Import(AssetLoadContext context); }   // sampled keyframe poses (raylib's sampling)
```

- **M19, raylib backend:** images, fonts and animations call raylib's CPU functions on workers, as they do today.
  - `IModelImporter` calls `LoadModel`, because that is the only way to use raylib's glTF/OBJ loader. It copies the CPU streams into `MeshData`, which `MeshRaycast`, CPU skinning and bounds need anyway, and **adopts** raylib's GL buffers and textures into device handles through an internal `GlDevice.Adopt*`. This avoids a second upload and an image readback.
- **M20, SDL3 backend:** images, fonts, waves and animations keep using raylib's CPU entry points, which need no window: the same stb code gives the same pixels.
  - Models need a **C# glTF/GLB + OBJ importer**, because raylib's loader needs GL. The parser in `Physics3D/CollisionMesh.cs` and `Core/Animation/AnimationTiming.cs` is a start. This is the main M20 prerequisite outside the GPU work.

---

## 3. Shader strategy

### 3.1 M19 (GLSL 330, GL only, no visual change)

Leave the 24 shader files, the `#include` expansion, the `#define` injection and the variants alone. Only the following changes:

1. **Explicit vertex-input locations from the preprocessor.**
   - Known attribute names get `layout(location = N)`, using raylib's `glBindAttribLocation` table (`vertexPosition` 0 … `vertexBoneWeights` 7) and Yeti's 10, 14 and 15.
   - This is legal in GL 3.3 and matches the locations raylib binds, so nothing changes. It also removes a dependency on raylib's link-time binding.
2. **Logical texture units in a table:** name to unit (`texture0`→0, `yetiBones`→13, `shadowMap`→14, `localShadowMap`→15 …), held by `ShaderReflection`.
   - **GL:** the backend sets each sampler uniform to its unit once, after link. Today that happens per draw.
   - **SDL3:** the backend remaps the units to contiguous slots per stage. SDL requires samplers numbered 0..n-1 per stage, and the bone texture is a vertex-stage sampler. The documented unit numbers stay the public contract.
3. **`yeti_platform.glsl`** (2.5) and the 6 converted sites.
4. **Variants as data.** The compile key for a shader is (source asset, variant flags), with the flags `SHADOW_PASS`, `YETI_SKINNING` and the light-limit defines. `ShaderAsset`'s four `RlShader` fields become a small variant cache, so M20 can store one SPIR-V blob per key.
5. **`main` wrapping in the preprocessor:** rename `main` to `yeti_user_main` and add a wrapper `main`. In M19 the wrapper does nothing extra; in M20 it applies the depth fixup. Doing it now proves the rename against every user shader in the samples.

### 3.2 M20 (SPIR-V; DXIL and MSL later)

- **Language: stay on GLSL.**
  - Users already write GLSL 330 surface shaders and post effects, and the docs promise it.
  - The engine has 24 GLSL files.
  - glslang's relaxed Vulkan mode (`-R`: loose uniforms go into a default uniform block, plus `gl_VertexID`/`gl_InstanceID`) and auto-mapped bindings (`--amb`) accept this code nearly as-is.
- **Varyings get locations from a per-program name table** that the preprocessor injects into both stages. Auto-mapping assigns locations in declaration order per stage, which can mismatch between stages. GL 3.3 can't take varying locations, so this is M20 work only.
- **Descriptor sets are remapped to SDL's convention** (vertex: set 0 for textures, set 1 for uniforms; fragment: sets 2 and 3) by patching the `DescriptorSet`/`Binding` decorations after compile, or with glslang's binding-shift options.
- **Pipeline:**
  - Engine shaders compile to SPIR-V at build time. Each `(file, variant)` becomes a `.spv` with reflection JSON, embedded like today's sources.
  - User shaders are compiled the same way by `Yeti.Build` at publish time.
  - A runtime compiler is needed only for hot reload and the editor (Debug).
- **Targets:** Vulkan only on Windows and Linux, which are Yeti's targets (AGENTS.md). Two later options:
  - **D3D12:** DXIL from SPIR-V through SPIRV-Cross and DXC (or SDL_shadercross).
  - **Metal:** MSL through SPIRV-Cross.

| Option | Licence | Verdict |
|---|---|---|
| **glslang** (GLSL → SPIR-V) | BSD-3-Clause; some files Apache-2.0/MIT; its Bison-generated parser is GPL-3 *with the Bison exception*, which is fine to ship | **Recommended** for M20 |
| shaderc (wraps glslang) | Apache-2.0 | Alternative if its API exposes the relaxed rules; the M20 spike should check |
| SPIRV-Cross (reflection; SPIR-V → MSL/HLSL) | Apache-2.0 | **Recommended** for reflection in M20, and for MSL/HLSL later |
| SDL_shadercross | zlib (it bundles SPIRV-Cross and calls DXC) | Later, for D3D12/Metal |
| DXC (HLSL → DXIL) | LLVM/NCSA. Signing DXIL has needed Microsoft's redistributable `dxil.dll`, which is **not open source**, so it needs a rule-8 check | Later, only if D3D12 is wanted |
| Slang | Apache-2.0 with LLVM exception | Strong, but a new language for users, and its GLSL compatibility is partial. Runner-up |
| HLSL as the source language | n/a | No: users would have to rewrite their shaders |

All of these are **new dependencies, so they need the maintainer's approval** (rule 8). M19 adds none.

---

## 4. Package split and backend selection

### 4.1 Projects

| Project / package | References | Contains |
|---|---|---|
| `Yeti.Backend` *(new)* | Yeti.Core | Internal contracts (2.2–2.8), `RecordingDevice`, `NullPlatform`, `SilentAudio`, and one **public** opaque type, `ClientBackend` (abstract, internal constructor). `InternalsVisibleTo`: Yeti.Client, Yeti.Editor, Yeti.Backend.*, tests |
| `Yeti.Backend.Raylib` *(new)* | Yeti.Backend, Raylib-cs (`PrivateAssets="compile"`) | `RaylibBackend.Create()` (public), the raylib platform, input source, raudio backend, GL device (rlgl + the `GlSamplers`/`GlLimits`/query function table), importers, `RaylibFiles` |
| `Yeti.Client` *(same id)* | Yeti.Core, Yeti.Tiled, Yeti.Backend, **Yeti.Backend.Raylib** (`PrivateAssets="compile"`, the default) | All renderers and every current public type, unchanged. **No Raylib-cs reference.** |
| `Yeti.Editor` *(same id)* | Yeti.Client, ImGui.NET | `ImGuiRenderer` and `ImGuiPlatform` on the device. **No Raylib-cs or rlImGui-cs** |
| `Yeti.Backend.Sdl3` *(M20)* | Yeti.Backend, SDL3 bindings, glslang (Debug) | `Sdl3Backend.Create()` |

- **Why the contracts sit below `Yeti.Client`:** the raylib backend must be the default without the game adding anything. So `Yeti.Client` has to reference it, which means the backend can't reference `Yeti.Client`. A NuGet cycle is not allowed. The cost is that an SDL3 game also ships the raylib native library. That is harmless, and in M20 it is used anyway for raudio and the CPU decoders.
- **Headless rule:** `tools/check-headless.ps1` already rejects any graphics dependency in server projects. Add `Yeti.Backend*` to the list it rejects.

### 4.2 How a game picks a backend

Additive only:

```csharp
public sealed record WindowConfig { /* ...existing... */ public ClientBackend? Backend { get; init; } }  // null = raylib (OpenGL 3.3)

app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = Sdl3Backend.Create() }));   // M20
```

- **Why a `WindowConfig` property and not a separate plugin,** as the roadmap wording suggests: `ClientPlugin.Build` creates the window, resources and runner straight away. A config value can't arrive in the wrong order, and it stays one line.
- `ClientPlugin` resolves `config.Backend ?? DefaultBackend()`. `DefaultBackend()` is a separate method marked `[MethodImpl(NoInlining)]`, so a trimmed SDL3 build never loads the raylib assembly.
- `ClientPlugin` then inserts the platform, device and importers as internal resources, and sets `app.Runner = new ClientRunner(...)`.

### 4.3 What changes for `ClientPlugin`, the runner, templates and samples

- **`ClientPlugin`:** same constructors. Its body swaps `new RaylibRunner` for `ClientRunner` and passes the device to `Textures`, `Shaders`, `RenderTargets`, `Meshes`, `Models`, `LitShader`, `PostProcessor`, `GpuSkinning` and `Instancing`. These are all internal constructors.
- **`RaylibRunner`:** removed, and replaced by `ClientRunner` plus `RaylibPlatform`. It was internal.
- **`RaylibInputPlugin`** is the one public type named after raylib. It stays public, in the same namespace, with the same behaviour: `ClientPlugin` still adds it when the backend is raylib, and its system reads `IInputSource`.
  - A backend-neutral `InputBackendPlugin`, which `RaylibInputPlugin` derives from, is what other backends add.
  - Mark `RaylibInputPlugin` `[Obsolete]` in M20, not M19.
- **Templates and samples:** no change. The `ClientPlugin` calls in the 9 samples and 3 templates compile unchanged. `samples/publish.*` needs no change unless the native-library copy step lists packages by name; check this in step S11.
- **Tests:** `ClientHostTests` asserts `IsType<RaylibRunner>`, so it moves to `ClientRunner`. `RaylibEnumParityTests` and `RaylibInputMappingTests` move to a `Yeti.Backend.Raylib.Tests` project.

### 4.4 Editor: replacing rlImGui-cs

- **`ImGuiRenderer`** (Yeti.Editor, about 350 lines):
  - The font atlas becomes an RGBA8 `GpuTexture`, rebuilt by `UiScaling` when the scale changes. That replaces `rlImGui.ReloadFonts`.
  - Each frame, all vertices and indices go into `Transient` slices.
  - One pipeline: position, uv and RGBA8; straight alpha (RGB `SrcAlpha`/`InvSrcAlpha`, alpha `One`/`InvSrcAlpha`); no depth; no culling.
  - Each `ImDrawCmd` gets a scissor (clip rect × `FramebufferScale`), a texture binding and a `DrawIndexed`. `ImTextureID` is a `GpuTexture` value, so `TileEditor`/`TileMapPanel`'s `AddImage((IntPtr)tex.Id)` takes the device handle instead of the GL id.
- **`ImGuiPlatform`** (about 200 lines):
  - keys, mouse, wheel and modifiers from `InputDevices`; characters from `InputDevices.Text`
  - focus, the display size and `ContentScale` from `Window`
  - the clipboard and cursor shapes through `IPlatform`
- **Font Awesome:** rlImGui embeds the icon font. The editor would embed the same TTF and the glyph ranges itself.
- **`AssetInspector`'s model preview,** which uses `BeginTextureMode` and `DrawModelEx`, becomes a `RenderTarget` drawn through `RenderPass.Model`.
- The rlImGui-cs package reference is then removed.

### 4.5 Public API impact

**Zero breaking changes.** Additions only:

1. `WindowConfig.Backend`
2. the `ClientBackend` type
3. `RaylibBackend.Create()`
4. `InputBackendPlugin`

There are also three documentation updates. None changes a signature or today's behaviour:

- `RenderPass.Offscreen`: "Y is flipped" becomes "Y is flipped on backends that flip off-screen images (OpenGL)".
- The custom-shader docs in `Lighting` and `Components3D`: add `yeti_platform.glsl` and say that user shaders should use `yetiFragCoord()` and `yetiNdcToUv()` for screen-space work. A shader that reads `gl_FragCoord.y` directly will be upside down on SDL3, so M20 needs a decision (Q8).
- `WindowConfig.MsaaSamples`: the raylib 4x-only note becomes backend-specific.

The SDK boundary test needs one new allowed public type, `ClientBackend`. It holds no backend types.

---

## 5. Testing

### 5.1 Recording and null backend (in CI, no GPU)

- **`RecordingDevice : IGpuDevice`** records structs: pass begin/end with targets and load ops, pipeline keys, buffer and texture writes with byte hashes, bindings, uniform blocks (member, value), and draws (counts, instances).
- **`Validate()` enforces the SDL3 rules against the GL-path renderers:**
  - no upload inside a pass
  - each region written once before it is read
  - no texture sampled while it is a bound attachment (the decal depth-copy case)
  - pipeline formats match the pass targets
  - draws only inside passes
  - every handle is valid
- **`NullPlatform`:** a fixed-size window, scripted input, `SilentAudio`. A test builds a real `ClientPlugin` app with `WindowConfig.Backend = TestBackends.Recording()` and runs N frames on Linux CI. This lets tests cover the renderers, which are logic-only today. Examples:
  - one instanced draw per mesh/material batch, with N instances
  - cascades × casters in the shadow pass
  - the bone offset per instance
  - the off-screen pipeline culls front faces
  - post-processing with nothing enabled records no extra pass
- **Command-stream snapshots:** a short text dump per sample scene (draws grouped by pass, pipeline keys, counts), kept in git. Once each step lands, a later step that changes a draw shows up as a diff.

### 5.2 Proving "no visual change"

1. **Deterministic captures (step S0, before any code moves).**
   - Add an internal `YETI_DEBUG_FIXED_DELTA=0.016666` to the runner, so the frame time is constant, and `--smoke-frames N` to the samples' arguments. `--smoke N` is wall-clock based today, and the DialogueDemo timeline runs on real time.
   - Seed or disable client-only randomness in the golden scenes. Particles are the known case.
2. **Golden set.** Capture each on the maintainer's Windows machine:
   - Bounce, Platformer, Sandbox3D (default, forest, VFX and dialogue scenes)
   - Forest: overview, forest, `--hour 21`, `--top-down`
   - one editor frame (`--editor`)
   - a render-target and post-processing scene

   Keep them outside git as a CI/local artifact (Q6), because they depend on the driver.
3. **Compare.** Add `tools/compare-shots`, a small C# tool with no dependencies (PNG decode through System.IO.Compression), which writes a diff PNG.
   - Pass when the images are exactly equal.
   - Text and ImGui steps may have **≤1 LSB on ≤0.1 % of pixels**.
   - Anything else needs a human look, and the hand-off must describe it.
4. **Behaviour:** `Forest.Client --smoke-flow` reports PASS for every step, after every step of the plan.
5. **Performance:** run `Forest --smoke 6 --bench` and `Sandbox3D --forest --smoke 6 --bench` before and after. Allow at most 5 % regression in frame time. The GL backend adds state diffing and a by-name uniform write, so watch it.

---

## 6. Work plan

Each step builds with 0 warnings, passes the tests, and matches the goldens. Steps marked ∥ can run in parallel worktrees once the steps they depend on are merged. Sizes are lines touched (moved, changed or added).

**Transition rule:** until S11, the device's GL backend and leftover raylib calls share one context. `GlDevice` gives two calls:

- **`EnterRaylib()`** flushes the device's state and resets the bound program, VAO and textures.
- **`LeaveRaylib()`** calls `rlDrawRenderBatchActive()` and invalidates the state cache.

These wrap every remaining raylib call site, and `GlDevice.GlId(handle)` gives transitional `Texture2D`/`Shader` structs to raylib code that isn't ported yet. Both go away in S11.

| # | Step | Files (main) | Size | Depends on | ∥ |
|---|---|---|---:|---|---|
| S0 | **Baseline harness:** fixed delta, `--smoke-frames`, seeded golden scenes, `tools/compare-shots`, capture the goldens and bench numbers | RaylibRunner, sample Program/WindowArgs, `tools/compare-shots/` | 500 | none | ∥ S1 |
| S1 | **Project split + platform:** create `Yeti.Backend` and `Yeti.Backend.Raylib`; `ClientBackend`, `WindowConfig.Backend`; `IPlatform`/`IWindowSurface`/`IInputSource`; `ClientRunner` + `RaylibPlatform`; move Window/DisplayScale/input polling/clipboard; `NullPlatform`. Yeti.Client keeps its Raylib-cs reference for now | csproj ×3, Yeti.slnx, ClientPlugin, RaylibRunner→ClientRunner, Window, DisplayScale, RaylibInputPlugin, LevelTools, DebugOverlay (`GetFPS`), check-headless/boundary scripts, ClientHostTests | 1,500 | S0 (goldens) | |
| S2 | **Audio behind `IAudioBackend`** + `SilentAudio` | Audio, AudioAssets, Reverb | 400 | S1 | ∥ S3 |
| S3 | **Device contracts + GL device + `RecordingDevice`** (unused by the renderers yet), with unit tests for pipeline diffing, deferred destroy, transient ring and validation. `GlSamplers`, `GlLimits` and the query table move in | Yeti.Backend/*, Yeti.Backend.Raylib/Gl*.cs, tests | 2,800 new | S1 | ∥ S2 |
| S4 | **Resources on the device:** textures (filters, wrap, mips; font atlases to RGBA8), render targets, shadow atlases, meshes (streams, u16/u32), models (raylib import + adopt), terrain VAO→streams, instance and bone buffers. Transitional `GlId` adapters | Textures, Fonts, RenderTargets, ShadowMap, Meshes, Models, ModelAnimations, Animator (CPU-skin dynamic buffers), GpuSkinning, Instancing, TerrainKind (resources), DecalRenderer (buffers), PostProcessing (buffers), Impostors (atlas) | 2,000 | S3 | |
| S5 | **Shaders + uniforms:** `CreateShader` with the preprocessor (explicit locations, unit table, `main` wrap, `yeti_platform.glsl` + the 6 sites), variant cache, `ShaderReflection` + `UniformWriter`; port the 297 location/value sites. Transitional `RlShader` built from the device program so `DrawMesh` still works | Shaders, LitShader, DepthShaders, PostProcessing, TerrainKind, Impostors, DecalRenderer, SkyRenderer, Instancing, RenderPass (`SetUniform`), ModelRendererKind, all `.glsl` includes | 2,200 | S4 | |
| S6 | **2D: `Batch2D` + `TextRenderer`;** port shapes, sprites, tiles, text, RichText, UI, `Draw`/`Draw.Screen`, 2D particles, `RenderPass` 2D methods, Camera2D passes | Draw, ShapeKinds, SpriteTextKinds, RichText, TileLayerKind, TileMap2DKind, UiRender, ParticleKinds (2D), RenderPass (2D half), RenderPipeline (2D cameras) | 1,800 | S5 | ∥ S7a |
| S7a | **3D core:** `MeshDraw` (replaces `DrawMesh`), camera passes with `ViewState` (end of the matrix stack), scissored `ClearRect`, pipeline-keyed culling and off-screen flip, `RenderPass.Mesh`/`Model`/`MeshInstanced`, instancing on per-instance streams | Renderer3D, MeshRendererKind, ModelRendererKind, RenderPass (3D half), Instancing, LitShader (binding) | 1,600 | S5 | ∥ S6 |
| S7b | **Shadows:** cascade, spot and point atlas passes, depth pipelines, `SHADOW_PASS` variants, the atlas sampled on units 14/15 | ShadowMap, DepthShaders, Renderer3D (shadow passes) | 900 | S7a | ∥ S7c, S7d |
| S7c | **Skinning:** the bone texture uploaded outside passes (before the frame's first pass), bone streams at 6/7, `instanceBoneOffset` at 15, the CPU fallback on dynamic buffers, skinned instancing | GpuSkinning, Animator, AnimatedModelKind, Animators | 700 | S7a | ∥ S7b, S7d |
| S7d | **World and effects:** terrain, scatter, LOD and impostors (bake + draw), mesh particles, 3D billboards and trails (`Batch3D`), decals (depth `CopyTexture`), sky, 3D `Draw` debug | TerrainKind, Scatter, LodRendering, Impostors, MeshParticles, ParticleKinds (3D), Trails, DecalRenderer, SkyRenderer, Draw (3D) | 2,000 | S7a | ∥ S7b, S7c |
| S8 | **Post-processing and render targets as passes:** HDR buffer pool, bloom chain, SSAO, tone mapping and grading, user `PostEffect`s, target cameras; screenshots through `Readback` | PostProcessing, RenderTargets, Window (screenshot), ClientRunner | 1,200 | S6, S7a | ∥ S9, S10 |
| S9 | **GPU timers through `Timestamp`** | RenderProfiling | 200 | S3 | ∥ S8, S10 |
| S10 | **Editor:** `ImGuiRenderer` + `ImGuiPlatform`, Font Awesome, AssetInspector preview, `AddImage` handles; remove rlImGui-cs | DebugOverlayPlugin, UiScaling, AssetInspector, TileEditor, TileMapPanel, Yeti.Editor.csproj | 900 | S6 | ∥ S8, S9 |
| S11 | **Cut over:** remove the Raylib-cs references from Yeti.Client and Yeti.Editor; delete the `GlId`/`EnterRaylib` adapters; a boundary check that only `Yeti.Backend.Raylib` references Raylib-cs; validation tests; command-stream snapshots; DocFX guides (rendering, custom shaders, window, editor) compile-checked; D-073 recorded; full goldens, smoke-flow and bench | csproj, tools/check-*.ps1, tests, docs/guides | 800 | all | |

**Order and parallelism.**

```
S0 → S1 → {S2 ∥ S3} → S4 → S5 → {S6 ∥ S7a} → {S7b ∥ S7c ∥ S7d ∥ S10 (after S6)} → {S8 ∥ S9} → S11
```

That is about 19k lines touched over 14 merges, and at most 3 or 4 worktrees at once. `RenderPass.cs` is touched by both S6 and S7a, but S6 takes only the 2D methods and S7a only the 3D methods, so they can merge in either order.

**Riskiest pieces**, from most to least risky:

1. **Text (S6).** raylib's glyph-quad and padding math, `MeasureTextEx` widths (UI layout depends on them), RichText italics, and the RG8 to RGBA8 atlas change. Port line for line and diff the goldens for every UI scene.
2. **GPU skinning (S7c).** The u8×4 bone indices, the RGBA32F bone texture sampled in the vertex stage (a vertex sampler slot in SDL3), a combined instance stream (matrix, color, bone offset; stride 72), and the CPU fallback's dynamic buffers. Test: the recording device checks the offset of every instance and that the bone upload happens outside passes.
3. **Shadows (S7b).** Several viewports in one atlas pass, front-face culling against the off-screen flip, the comparison against the depth texture, and the point-light faces. The depth range stays GL's (2.5), so the bias values are unchanged.
4. **Instancing (S7a).** The instance data moves from a reused VBO with divisors to transient per-instance streams. Cost per draw on GL: keep a VAO cache keyed by (layout, buffers) and rebind only the instance stream.
5. **The rlImGui swap (S10).** Input capture and the text-field focus between the game and the editor, the DPI framebuffer scale for scissors, the font atlas rebuild timing, and the cursor shapes. Check by hand that docking, drag and drop, and IME still work.
6. **The transition (S4–S10).** GL state leaking between rlgl and the device. Mitigation: `EnterRaylib`/`LeaveRaylib`, plus a Debug-only `glGetError` check at each boundary.

---

## 7. Open questions for the maintainer

| # | Question | Recommendation |
|---|---|---|
| Q1 | Should the device and platform contracts be public, so that third parties can write backends? | **Internal** (with `InternalsVisibleTo` for Yeti.Backend.*) through M20. Publish them only once two backends have shaped them. |
| Q2 | Default backend packaging: `Yeti.Client` depends on `Yeti.Backend.Raylib`, or games add a backend package themselves? | **`Yeti.Client` depends on it (the default).** No game, template or sample changes; the cost is that SDL3 games also ship raylib's DLL, which they use for audio and decoding anyway. |
| Q3 | How does a game select a backend: `WindowConfig.Backend` or a backend plugin? | **`WindowConfig.Backend`**: it can't arrive in the wrong order, and it is one line. Change the roadmap wording ("one plugin") to match. |
| Q4 | M20 shader toolchain? | **GLSL kept as the source; glslang for SPIR-V (BSD-3); SPIRV-Cross for reflection (Apache-2.0).** Slang is the runner-up. Approval needed (rule 8). |
| Q5 | M20 API targets? | **Vulkan only, on Windows and Linux.** Add D3D12 only if needed (`dxil.dll` is closed-source and would need a rule-8 ruling); Metal only if macOS becomes a target. |
| Q6 | Where do the golden screenshots live? | **Outside git**, on the maintainer's Windows machine and as a CI artifact, because they depend on the driver. Command-stream snapshots go **in git**. |
| Q7 | Audio and decoding in M20: keep raylib's raudio and stb decoders under the SDL3 window, or move to SDL3 audio (plus a mixer) and pure-C# decoders? | **Keep raylib** for audio, images, fonts and animations: exact parity and no new dependencies. Write only a **C# glTF/OBJ importer**. |
| Q8 | User shaders that read `gl_FragCoord.y` directly will be flipped on SDL3. Should we rewrite them automatically? | **No.** Document `yetiFragCoord()` in M19 and warn in M20 when the shader text uses raw `gl_FragCoord`. Automatic rewriting would need `#define` tricks that break user code. |
| Q9 | GPU timers on SDL3, whose GPU API has no timestamp queries? | **Accept it.** `Caps.TimestampQueries = false`, and the profiler shows CPU times with "GPU n/a". Revisit if SDL adds queries. |
| Q10 | Font Awesome, embedded by the editor itself after rlImGui-cs is removed, is SIL OFL 1.1 (a font licence, not in rule 8's list). | **Keep it** (it ships today inside rlImGui-cs), and record that OFL is allowed for bundled fonts. Otherwise drop the icon glyphs. |
| Q11 | Should M19 also move the engine's uniforms into std140 blocks (faster on GL, and a better match for SDL3)? | **No.** User shaders declare engine uniforms loose by name, which is a documented contract. Keep loose uniforms and rely on the relaxed rules. Consider a `YetiFrame` block after M20, as an opt-in. |

---

## 8. Proposed D-073 (paste into `docs/DECISIONS.md`)

**D-073: Render and platform backend abstraction** (2026-12-19, M19; groundwork for SDL3 GPU in M20)
- **Why:** to add a modern GPU backend (SDL3 GPU: Vulkan first, later D3D12/Metal) without forking the engine, and with no public API or visual change for games.
- **Layers** (all internal):
  - **GPU device:** `IGpuDevice` and `ICommandList`, shaped like SDL3 GPU.
    - handles with generations and deferred destruction
    - immutable `PipelineDesc` objects, cached by value
    - explicit render passes with load/store ops and a scissored `ClearRect`
    - one uniform block per program, written by member name and pushed per draw
    - a per-frame transient ring; uploads only outside passes
    - asynchronous readback and timestamps
  - **Platform services:** `IPlatform` (window and surface, input source, clipboard, cursor, time, audio).
  - **CPU importers:** image, font, model and animation importers, separate from GPU upload.
  - **Above the device:** Yeti's `Batch2D`, `Batch3D`, `TextRenderer` and `MeshDraw` replace raylib's immediate drawing and `DrawMesh`.
- **Recording:** the contract is record-then-submit. The GL backend executes each call immediately; SDL3 replays the frame with one leading copy pass. A region may be written at most once before it is read in a frame, and `RecordingDevice.Validate` enforces this in CI.
- **Conventions:** C# keeps OpenGL clip space and `RenderPass.Projection` is unchanged. `GpuConventions` covers the off-screen Y flip, the clip depth range and the `gl_FragCoord` origin. Shaders reach them through `yeti_platform.glsl`. SDL3 vertex shaders get a z fixup, so depth buffers hold the same values on both backends.
- **Shaders:** GLSL 330 stays the source language, for the engine and for users. M19 adds:
  - explicit attribute locations
  - a table of logical texture units (the documented unit numbers stay the contract)
  - `main` wrapping
  - variant keys

  M20 compiles to SPIR-V with glslang's relaxed Vulkan rules, with SPIRV-Cross for reflection (both pending approval). Varying locations come from a per-program name table, and engine shaders and published games are precompiled.
- **Packages:**
  - `Yeti.Backend`: the contracts, the recording/null backends, and the public opaque `ClientBackend`
  - `Yeti.Backend.Raylib`: raylib window/input/raudio, the rlgl/GL 3.3 device, the raylib importers
  - `Yeti.Client`: backend-agnostic; references the raylib backend as the default
  - `Yeti.Editor`: its own ImGui renderer and platform on the device; rlImGui-cs removed

  Only `Yeti.Backend.Raylib` references Raylib-cs, and CI checks this.
- **Selection:** `WindowConfig.Backend` (null means raylib). It is additive, so games, templates and samples don't change. `RaylibInputPlugin` stays public, on top of a new `InputBackendPlugin`.
- **Proof:** deterministic golden screenshots (fixed delta, `--smoke-frames`) compared before and after each step; Forest `--smoke-flow`; benches within 5 %; command-stream snapshots in git.
- **M20 scope:** SDL3 window, input and GPU (Vulkan), plus a C# glTF/OBJ importer. Audio and the image, font and animation decoders stay on raylib's CPU code. SDL3 has no timestamp queries, so the GPU profiler reports "n/a" there.
