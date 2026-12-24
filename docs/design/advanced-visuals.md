# M22 design: advanced visuals

Status: **implemented** (D-076, PR #11, merged 2026-12-20). Approved 2026-12-20: the maintainer chose the recommendation
for D1, D2 and D5; the rest are the orchestrator's design.

M22 adds the modern lighting and effects pass to Yeti, mostly on the SDL3 GPU backend (Vulkan, and Metal on macOS),
and grows a showcase sample with it. The target is a dense outdoor forest at 60 fps, 1440p, on a mid-range GPU
(RTX 3060 / RX 6600 class), with each feature switchable live.

## 1. What we start from

- **Lighting:** a Blinn-Phong style `lit` shader. Lights are uniform arrays (`MAX_POINT`, `MAX_SPOT`) chosen per draw by
  `LightSelection`. SDL3 limits each stage's uniforms to 4 KB (D-074), so the light count can't simply grow.
- **Shadows:** cascaded shadow maps in an atlas. **AO:** SSAO plus blur. **Post:** bloom (down and up chain), tone
  mapping (`ToneMapper`), colour grading, custom `PostEffect`s. **Sky:** procedural with fog. **Particles:** CPU
  simulated, drawn instanced (`Particles/`). **Foliage:** CPU `Scatter`, instancing, LOD and impostors.
- **Device contract (`IGpuDevice`, `ICommandList`):** render passes, vertex, index and uniform buffers, sampled and
  render-target textures, transient ring. No compute, no storage buffers or textures, no indirect draws.
- **GL (raylib) backend:** OpenGL 3.3 core. There's no compute or storage buffers in 3.3, and macOS caps GL at 4.1,
  which has none either.
- **SDL_gpu:** has compute pipelines, read-only storage buffers and textures in graphics stages, read-write storage
  in compute, indirect draws (`SDL_DrawGPUIndexedPrimitivesIndirect`) and compute dispatch indirect. It has **no
  timestamp queries** (`GpuCaps.TimestampQueries` is false on SDL3), no geometry or tessellation shaders, and no
  multi-draw-indirect-count.

## 2. Decisions

### D1. What raylib/GL gets **(human)**

Recommendation: **split by what the feature needs.**

- **Both backends (fragment-only work):** PBR materials, image-based lighting, tone mapping and auto-exposure (the
  exposure average done with mip reduction on GL), the improved bloom, GTAO, depth of field.
- **SDL3 only (needs compute or storage buffers):** clustered lighting, GPU particles, GPU foliage, volumetric fog,
  TAA (needs motion vectors, which are possible on GL, but its history and reprojection are tuned on SDL3 only), SSR.
  On GL these stay at today's behaviour: the light-selection limit, CPU particles, CPU scatter, distance fog, FXAA or
  MSAA.
- Features ask `GpuCaps` (new flags, below) and fall back quietly. A game that turns on an SDL3-only feature on GL
  gets one warning in the log, not an error.

Alternatives: SDL3 only for everything (cheaper: the GL path is frozen; GL games keep today's look); or GL fallbacks
for every feature (the most work, for a backend that is becoming the compatibility path).

### D2. Lighting model **(human)**

Recommendation: **PBR (metallic-roughness, GGX) becomes the default lighting for 3D.** glTF materials already carry
metallic, roughness, normal, occlusion and emissive maps, and SharpGLTF imports them. `Lighting.Model = Classic`
keeps today's look for games that want it (mechanism, not policy). Every 3D golden is re-baselined once, in the PBR
step, after a human look.

Alternative: PBR opt-in per material, Classic stays the default (no golden churn, but new games get the old look).

### D3. The device contract additions

All `internal`, like the rest of the contract (D-073). The recording device validates every rule below, so the tests
catch misuse without a GPU.

- `BufferUsage.Storage` (read in any stage, written in compute), `BufferUsage.Indirect`.
- `TextureUsage.Storage` (read-write in compute), and 3D textures (`TextureDesc.Depth`) for froxels.
- `IGpuDevice.CreateComputeShader(ComputeShaderDesc)` and `GetComputePipeline`. GLSL `#version 450` compute, through
  the same glslang, SPIRV-Cross and cache path as graphics shaders (ShaderAbi 4). Workgroup size comes from the
  source.
- `ICommandList.BeginComputePass(writes)`, `Dispatch(x, y, z)`, `DispatchIndirect(slice)`, `EndComputePass()`.
  SDL_gpu declares a compute pass's written resources up front, so the contract does too.
- `ICommandList.DrawIndirect` and `DrawIndexedIndirect(slice, count)`, a loop of single indirect draws (SDL_gpu has no
  draw count from a buffer).
- Binding storage buffers and textures to graphics stages (`StorageBinding`), next to `TextureBinding`.
- `GpuCaps`: `Compute`, `StorageBuffers`, `IndirectDraws`, `Textures3D`. False on GL 3.3, true on SDL3.
- No readback in the frame. Debug readback for tests only (`ReadBufferForTests`), which waits for the GPU.

### D4. Measuring GPU cost without timestamps

SDL_gpu has no timestamp queries, so the showcase's per-feature cost readout can't time passes on the GPU. Proposal:
**an A/B frame-time probe.** The panel's "measure" button turns the feature off and on over alternating 60-frame
windows with v-sync off, and reports the median frame-time difference. It's labelled "frame time delta", not "GPU
time". GL keeps its real pass timings in the profiler. If SDL ships GPU timestamps later, the probe switches to them.

### D5. The showcase sample **(human: assets)**

`samples/Showcase` (working title "Valley"): a valley at night that turns to dawn on a time-of-day slider, with
lantern-lit huts, a campfire, a stream, dense grass and trees, fireflies, embers and rain. It stays simple to play:
a free-fly camera and a walk mode. Every feature has a toggle and an A/B "measure" button in a settings panel built
with the M21 settings menu.

- **Assets (human):** proposal: CC0 assets only (Poly Haven HDRIs, models and textures; ambientCG materials), credited
  in `samples/Showcase/CREDITS.md`, with a size cap of 60 MB in the repo. Terrain, grass and particles are generated
  procedurally, which keeps the download small. Alternative: only procedural and existing Forest assets (no new
  downloads, plainer visuals).
- **Goldens:** three fixed shots (night, dawn, rain), SDL3 only. Under D1, Forest and the other samples keep their
  goldens on both backends.
- It's the pitch deck's demo video once it looks right.

### D6. Quality tiers

Each feature gets a setting with a documented default and joins `QualityTiers`:

- **Low:** PBR on, no IBL specular, no advanced features.
- **Medium:** adds GTAO and TAA.
- **High:** adds clustered lighting, GPU particles and foliage, volumetric fog at half resolution, and SSR.
- **Ultra:** volumetric fog at full resolution, depth of field, and larger particle and foliage budgets.

A game can ignore the tiers and set each feature itself.

## 3. Features in brief

1. **PBR and IBL:** split-sum IBL from the sky, baked into a cubemap when the sky changes: irradiance as spherical
   harmonics, prefiltered specular in mips, and a BRDF lookup table generated once. Normal maps with MikkTSpace
   tangents (from glTF, or generated at import). Reflection probes: placed boxes, baked on demand, parallax
   corrected.
2. **Post stack:**
   - auto-exposure (histogram in compute on SDL3, mip average on GL)
   - an ACES-fit or AgX filmic tone mapper added to `ToneMapper`
   - GTAO replacing SSAO, which stays as an option
   - dual-filter bloom with a dirt mask
   - depth of field (bokeh, half resolution)
   - SSR (hierarchical depth trace, fading to the probes)
3. **TAA:** Halton jitter on the projection; motion vectors from current and previous `RenderMatrix` (skinned meshes
   keep last frame's bones); history clamped in YCoCg with variance clipping; a sharpening pass. When TAA is on, it
   replaces MSAA.
4. **Clustered lighting:** a 16×9×24 grid of clusters with logarithmic depth slices, built in compute each frame. One
   storage buffer holds the lights and another the per-cluster light lists. Lit shaders loop over their cluster. The
   target is 1,024 lights, with today's uniform path as the GL fallback.
5. **GPU particles:** emitters keep today's `ParticleEmitter` components. Simulation runs in compute over a ring of
   particle structs, with depth-buffer collision, curl-noise wind and sorting for alpha (bitonic) where needed.
   Drawn indirect. The target is 1,000,000 particles at about 1 ms.
6. **GPU foliage:** the CPU scatter rules (density maps, slope, exclusion) are evaluated in compute per tile around
   the camera. Frustum and Hi-Z culling in compute, drawn indirect. Wind in the vertex shader, and grass that bends
   away from interactors (`FoliageInteractor` component, up to 32 positions in a buffer).
7. **Volumetric fog:** a 160×90×64 froxel volume. In compute: inject density (height fog plus noise) and lights,
   including the shadow map for god rays; integrate front to back; apply in the lit and sky shaders. Temporal
   reprojection when TAA is on.

## 4. Steps

Branch `m22-visuals`. S1 comes first; after that the steps split into two worktrees (A: S2, then S3 and S4; B: S5,
then S6 and S7). The showcase grows in every step.

| Step | What | Backends |
|---|---|---|
| S1 | Device contract additions (D3), SDL3 implementation, recording-device validation, self-test cases, ShaderAbi 4 | SDL3 (GL reports no caps) |
| S2 | PBR, IBL, reflection probes; golden re-baseline after the maintainer's look (D2) | both |
| S3 | Post stack: exposure, filmic tone map, GTAO, bloom, DoF | both (compute parts SDL3) |
| S4 | TAA and motion vectors, then SSR | SDL3 |
| S5 | Clustered lighting | SDL3 |
| S6 | GPU particles | SDL3 |
| S7 | GPU foliage and interaction | SDL3 |
| S8 | Volumetric fog and god rays | SDL3 |
| S9 | Showcase polish: assets, panel, A/B probe, goldens | SDL3 |
| S10 | Docs (DocFX guides, capability matrix), integration checks once, review, PR | both |

Each check runs once (AGENTS.md): specialists build and run their own filtered tests, and the full list runs once,
at S10.

## 5. Risks

- **Bandwidth on lavapipe CI:** compute-heavy tests are slow on a CPU rasterizer. Keep CI cases tiny (a 64×64 target,
  a few hundred particles) and test the real sizes with the device self-test on a GPU.
- **TAA and foliage ghosting:** the hardest image-quality problem of the milestone. Budget time for tuning against the
  showcase, not just a test scene.
- **Golden churn from PBR:** one deliberate re-baseline, after the maintainer looks.
- **macOS (experimental):** Metal has no 3D storage-texture writes on some older GPUs. Volumetric fog checks a caps
  flag and falls back to distance fog.
