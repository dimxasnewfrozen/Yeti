# M23 design: renderer v2 on native Vulkan

Status: **proposal** (design spike for M23). Author: client-engineer. Date: 2026-12-20. Branch `m23-native-vulkan`.

## Status (M23a)

This design was accepted as D-077. What M23a built, against the plan in section 5, is recorded in D-077's addenda in
`docs/DECISIONS.md`; the design below is kept as written.

- **Built as designed:** the native device (A2), the v1 shim at parity (A3), contract v2 with the full and portable
  tiers, the render graph and the portable adapter (A4), the bindless heap and shader interface v2 (A5), and the frame
  as one render graph on every backend (A6).
- **A6 was split** into A6 (the frame recorder), A6b (the whole camera chain switched to native conventions at once,
  because shared images couldn't flip feature by feature), A6c (per-draw storage; mesh/lit and shadows on v2) and A6d
  (terrain, sky and IBL, the post core and 2D on v2). The Hi-Z kernels, foliage, particles, fog, decals, impostors and
  user GLSL 330 shaders stay v1 until B5. v2 programs use a finite-far reverse-Z projection while v1 islands share
  depth (A6b decision 1); atlases keep v1's layout (A6b decision 2, refined in A6c).
- **A7 is partial:** meshoptimizer import, the `YETI_meshlets` GLB stream and the mesh-shader path with frustum and
  cone culling are built, but `MeshletRendering` defaults to `Off` (not the design's `Auto`) because it measured slower without
  Hi-Z. Two-pass Hi-Z occlusion and the compute + `drawIndexedIndirectCount` fallback moved to M23b B0.
- **A7b** (added): validation fixes found once CI caught the native backend's messages, and a performance
  investigation. Native is GPU-bound on the v2 twins' fragment stage (Forest about 16 % slower than SDL3; Showcase on
  par).
- **Native is opt-in at M23a's merge,** not the default D7 and Q4 planned: the maintainer's rule is to flip only at parity.
  The fragment-path redesign and the default flip landed in M23b B0a: `WindowConfig.Backend = null` is native Vulkan on Windows/Linux (SDL3 below the baseline and on macOS).
- **Not yet built from this design:** the documented v2 user shader interface (D8), and VMA memory aliasing for
  transients (graph phase 2). D7's automatic selection landed in M23b B0a; D9's GPU-time mode in M23b B6.

## B5 migration status (M23b B5a survey, 2026-12-21)

**Status:** the B5a and B5b rows below are done (D-077's B5a and B5b addenda). B5c is done: part 1 (user shaders on v2 twins, the deprecation and the migration guide), part 2 (the shim's drawing path deleted, D-077's B5c part-2 addendum) and part 3 (the infinite far plane, D-077's B5c part-3 addendum).

What still records through the v1 shim (`VulkanGpuDevice`'s v1 path: `ICommandList` with v1 programs, texture units as
per-draw descriptor sets, the merged uniform block in the dynamic-offset ring, SDL3's SPIR-V) on the native full tier,
after B4. "Workarounds" are the SDL_gpu-shaped habits each system still carries there. Sizes count the lines a move
touches (C# + GLSL). Every row keeps its v1 path on SDL3 and raylib (the portable tier).

| System | Files | v1 features it relies on | Workarounds carried on native | Size | Step |
|---|---|---|---|---|---|
| **GPU foliage culling** | `Foliage/GpuFoliage.cs`; `foliage_reset/place/args.comp` | v1 kernels; `place`'s ~2 KB merged block (64 exclusions, 8 prototypes × 6 arrays); storage slots 0–7 and 6 Hi-Z images bound per dispatch | one compute pass per dependent dispatch; arguments in their own `Storage|Indirect` buffer; instance lists bound as vertex-buffer ranges because storage binds whole and `firstInstance` is 0; read-only Hi-Z images rewritten as sampled (`Sdl3ShaderRewrites`, ShaderAbi 5) | 700 C# + 440 GLSL | **B5a** |
| **Hi-Z kernels** (`foliage_hiz_depth/reduce.comp`) | `GpuFoliage.cs`, `PostProcessor.Temporal.cs` (SSR's nearest-depth pyramid), `Meshlets/MeshletOcclusion.cs` | v1 kernels; `sceneDepth` on a unit; storage images | the read-only image rewrite; one pass per level | 70 GLSL + 3 callers | **B5a** (all three callers) |
| **Foliage draws** (GPU and CPU layers) | `Foliage/FoliageKind.cs` (`FoliagePrograms`), `foliage.vert` with `lit.frag`, `shadow.frag`, `shadow_cutout.frag`; `MeshDraw.DrawInstancedIndirect`, `LodDrawIndirect` | three v1 programs; wind and 32 interactors (~700 B) pushed per prototype; material maps on units; fog through storage slot 12 | motion data and last bones on units 9/10; fog in storage slot 12; per-attachment-count fragment modules (lit.frag's G-buffer outputs); `SpirvLayout.Fix` on SDL3's SPIR-V; v1 reverse-Z through the shim's inverted depth range | 250 C# + 130 GLSL | **B5a** |
| **GPU particles, simulation and sort** | `Particles/GpuParticles.cs`; `particles_emit/args/simulate/prefix/scatter/keys/sort/sort_local/unpack.comp`, `particles_common.glsl` | nine v1 kernels; storage slots 0–11; `DispatchIndirect` | one compute pass per dependent dispatch (5 per frame plus 3–20 for the sort); indirect arguments in their own buffers; one graphics use per written buffer; storage binds whole | 900 C# + 650 GLSL | **B5a** |
| **GPU particles, draw** | `GpuParticles.Draw`, `particles_gpu.vert/frag` | a v1 program reading storage in the vertex stage (slots 0, 5, 6, 10), the clusters (13–15) and the fog (12); a ~1 KB merged block with 8 point and 8 spot lights; one `DrawIndexedIndirect` per emitter | fog in storage slot 12 (`imageLoad`, no sampled use); light clusters at fixed slots | 150 C# + 170 GLSL | **B5a** |
| **CPU particles, trails** | `Particles/ParticleKinds.cs`, `MeshParticles.cs`, `Trails/Trails.cs` | billboards and trails go through `Batch3D` on Batch2D's default program, mesh particles through the lit program | none: both have had v2 twins since A6c/A6d (only a custom `Material.Shader` on a mesh particle stays v1, see user shaders) | 0 | done (A6c/A6d) |
| **Volumetric fog** | `FroxelFog.cs`; `fog_inject/scatter/integrate.comp`, `fog_common.glsl`; readers through `yeti_fog.glsl` | three v1 kernels; `scatter`'s ~1 KB block; 3D storage images; a `sampler3D` history; clusters at slots 13–15 | one compute pass per dependent dispatch; the volume read with `imageLoad` through storage slot 12 by v1 readers (storage-only volumes, since SDL_gpu can't sample what a graphics stage reads as storage) | 540 C# + 340 GLSL | **B5a** |
| **Light clusters build** | `ClusteredLights.cs`, `clusters_build.comp` | one v1 kernel | its own compute pass | 300 C# + 130 GLSL | **B5b** |
| **Decals** | `DecalRenderer.cs`, `decal.vert/frag` | a v1 program through `MeshDraw.DrawWithState`; a depth copy | fog slot 12; units | 230 C# + 65 GLSL | **B5b** (the depth copy stays: see below) |
| **Impostors** (scatter and foliage impostor levels, their bake) | `Impostors.cs`, `impostor*.vert/frag` | three v1 programs; `LodDrawIndirect` for GPU foliage's impostor slots | units; the atlas keeps v1's layout (A6b decision 2) | 570 C# + 200 GLSL | **B5b** (the atlas layout stays) |
| **LOD crossfades, scatter** | `LodRendering.cs`, `Scatter.cs` | mesh levels already draw through the lit twins (`lodFade` is in the draw record); only impostor levels stay v1 | (with impostors) | 0 beyond impostors | **B5b** |
| **Editor** | `ImGuiBackend/ImGuiRenderer.cs`, `AssetInspector.cs` (preview) | two v1 programs, `BindTextures`, `PushUniforms` | none beyond the shim | 800 C# | **B5b** |
| **User GLSL 330 shaders** | `Shaders.cs`, `MeshDraw.cs` (custom `Material.Shader`/`Lighting.Shader`), `Batch2D.cs`, `RenderPass.cs`, `PostStack.cs` (`PostEffect`) | v1 programs: units 5–8, `texture0`, the merged block | all of the shim | `UserShaders2`, 510 C# | **B5c part 1** (twins; the v1 programs stay for reflection) |
| **The shim itself** | `Yeti.Backend.Vulkan/V1Shim/*` (3,359 lines), the v1 half of `FrameRecorder`'s islands | per-draw descriptor sets, the dynamic-offset uniform ring, SDL's set/binding layout, `FragmentOutputs` (per-attachment-count modules), `SpirvLayout.Fix` on v1 modules, flipped v1 viewports and the inverted depth range (finite-far reverse-Z), `ShimBarriers` | all of them; lavapipe's push-constant offset quirk is the self-test's own | −3,300 | **done (B5c part 2):** the drawing path is gone; the rest moved to `GpuDevice/` (below) |

**Not shim users** (checked): the ray-tracing, GI, VRS and meshlet kernels, the post core, sky, IBL, terrain, lit, shadow
and Batch2D default programs dispatch or draw v2 programs through `ICommandListV2`; their remaining `ICommandList` calls
are the portable tier's branches.

**After B5b** (checked, not surveyed): the native device recorded every v1 program that drew or dispatched through the
shim (`VulkanGpuDevice.ShimUsers`, `YETI_DEBUG_SHIM_USERS=1`; both removed in B5c part 2, where a v1 program's draw is
skipped and reported once, `SkippedPrograms`). Under validation, the Showcase
(`--rt on --vrs on`), Forest and the editor on Forest report none; Sandbox3D (`--decals --trails`) reports only
`toon.frag?surface`, its custom surface shader. The decals keep their depth copy: they draw in the camera's pass, whose
depth attachment is written there, so sampling it directly would need a read-only-depth section first (a renderer change,
not a shim workaround). The impostor atlas keeps v1's layout, as the shadow atlas does (A6b decision 2): its writer and readers moved together,
and the same unflipped bake gives the same atlas.

**drawIndexedIndirectCount.** No B5a system loops over single indirect draws of one pipeline. GPU foliage issues one
indirect draw per slot and mesh, each its own mesh, material and program, and GPU particles one per emitter, each its own
texture, blend and lights; a count buffer would only collapse draws of the same mesh and material. B5a therefore keeps one
indirect draw per slot, but on the full tier each draws its slot's range of one instance buffer with `firstInstance` (no
per-slot vertex-buffer range), and the arguments are written by the same kernel pass.

**Plan from here:**

- **B5a:** GPU and CPU foliage, the Hi-Z kernels, GPU particles (CPU particles are already v2), volumetric fog.
- **B5b:** light clusters, decals, impostors (with the impostor levels of scatter, LOD and foliage), the editor's two
  programs. After B5b only user GLSL 330 shaders use the shim.
- **B5c:** user GLSL 330 shaders through a compatibility prelude (`texture0` and units 5–8 as heap indices pushed per
  draw), the deprecation and migration guide, then the shim's deletion: the v1 path of `VulkanGpuDevice`, its descriptor
  sets and ring, `FragmentOutputs`, the v1 use of `SpirvLayout.Fix`, and the finite-far projection (A6b decision 1) gives
  way to the infinite far plane.
- **B5c part 1 (done):** user shaders get twins like the engine's (`UserShaders2`): every uniform a user stage declares
  is a member of its draw record, copied from the v1 block (v1's semantics exactly); names the mesh record or the
  engine's samplers carry keep the engine's macros; user samplers read the combined slot of their v1 unit. GLSL 330 is
  rewritten (declarations removed, `discard` demotes, an own vertex stage gets v1's 0..1 fix-up after its `main` and a
  `yeti_vertex.glsl` without it), shader interface v2 (`#version 460`, `YETI_UNIFORM`, `YETI_TEXTURE`, `yetiClip`)
  compiles directly. With it nothing a frame draws on the native full tier records through the shim.
- **B5c part 2 (open), what the deletion takes:** the v1 recording path of `VulkanGpuDevice` (v1 modules and
  pipelines, per-draw read sets and `ShimLayouts`, v1 uniform pushes, `BindTextures`/`BindStorage` for v1 programs,
  flipped v1 viewports, v1 compute dispatch) while v1 `CreateShader` stays for reflection (the twins copy from the v1
  block); the `YETI_DEBUG_NO_V2_*` switches (17 files), which fall back to that path; the v1 sections of the native
  self-test; and the native device tests that draw a v1 program as the twin's reference (about 3,500 lines), which need
  another reference (SDL3's device, or the twin against stored images). Resources, the ring, the heap, `FragmentOutputs`
  (v2 uses it for G-buffer programs) and `ShimBarriers` (resting layouts) stay, renamed out of `V1Shim/`. Then the
  infinite far plane: the twins' projection, every depth decode (`yetiDepth`, `yetiLinearDepth`, fog, SSR, AO, depth
  of field, decals, clusters, the sky) and the cascade splits.
- **B5c part 2 (done):** the shim's drawing path is deleted. `VulkanGpuDevice` (now in `GpuDevice/`, no longer "the
  shim") draws and dispatches v2 programs only, in graph passes and in the v1 contract's own passes alike: v1
  `CreateShader`/`CreateComputeShader` compile for the reflection alone (no modules, layouts or pipelines), and a v1
  program's draw or dispatch records nothing and is reported once (`SkippedPrograms`); `PushUniforms`, `BindTextures`
  and `BindStorage` are checked and ignored. Gone: `ShimLayouts` and the per-draw read and write sets, the per-slot
  descriptor pools, the v1 uniform copies into the ring, `yetiFragCoordFlip`'s device fill, the flipped viewports and
  v1 front faces, the reverse-Z compare flip for v1 pipelines, the v1 pipeline variants (`Natives` holds one pipeline
  per sample count) and `SpirvLayout.Fix` (only SDL3's v1 kernels needed it). Kept and renamed: the resources
  (`NativeTexture`, `NativeBuffer`, `NativeProgram`, `NativePipeline`, `NativeCompute`), the frame ring and its uniform
  sets (one layout, `UniformSetLayout`), the bindless heap, `FragmentOutputs`, `NativeFormats` and `TextureBarriers`
  (the resting layouts). A v2 program in a v1-convention pass still stores v1's standard depth reversed (an upright
  viewport with an inverted range), so the frame recorder's v1 passes are unchanged. The `YETI_DEBUG_NO_V2*` switches
  are gone. The native `--device-selftest` runs the device self-test with v2 twins of its programs (its v1 compute case
  is the graph and bindless self-tests'), and the graph self-test draws v2 programs on every tier. The device tests
  that drew a v1 program as a twin's reference now draw it on SDL3's device on the same GPU
  (`tests/Yeti.Backend.Sdl3.Tests/Vulkan/NativeReference.cs`): every one matched bit for bit, depth within one 24-bit
  step. Untranslatable user shaders fail on native with an error naming them and the migration guide.
- **B5c part 3 (done):** the infinite far plane. A perspective camera on the full tier draws with GL's infinite-far
  perspective (`CameraView.GlPerspectiveInfinite`: clip z = w − 2·near), which the passes' 0..1 fix-up and inverted
  depth range store as `near / distance` (reverse-Z, 0 only at infinity): the mapping changed, the passes did not.
  `CameraView.Projection` and `ViewProjection` are what the GPU draws with, so every depth consumer that is handed them
  (`yetiDepth` with the inverse projection in AO, DOF, SSR, TAA, decals, particles; the Hi-Z pyramids of foliage,
  meshlets and SSR; RT AO, reflections and their resolve; VRS's fog input; motion vectors and reprojection) decodes
  the new depth unchanged. `yetiDepth` stays `1 − stored`, now the infinite projection's standard depth (1 on the sky).
  `Camera3D.Far` keeps its meaning as the draw distance: `CullingProjection`/`CullingViewProjection` (the same x and y
  rows, the far plane at `Far`) feed frustum culling (CPU and GPU foliage), cascade fitting, picking rays, and the light
  clusters' and fog's slicing, which unproject the far plane. Shadow maps, probe captures and orthographic cameras keep
  finite projections. Two shader fixes: the sky's direction is homogeneous (its far point is at infinity), and depth
  unprojections clamp `w` (1 / distance, 0 on the sky) at 1e-7, which puts the sky at 10,000 km instead of a NaN. Depth
  stays Depth24 (X8_D24): one step of `near / distance` is about 6e-8, so the decoded distance resolves to ~0.1 % at
  2 km with `near` 0.1. A D32F depth would bring reverse-Z's floating-point precision gain; that is a separate choice.

**Direction (the maintainer, through the orchestrator, 2026-12-20).** M23 is **renderer v2**, not a third backend bolted on
beside the others:

- A native Vulkan backend becomes the **primary backend on Windows and Linux**. Its device contract is designed for
  modern Vulkan, not for GL 3.3: bindless resources, GPU-driven draws, timeline semaphores with synchronization2, a
  small render graph, and real GPU timestamps.
- raylib/GL 3.3 is **frozen**.
- SDL_gpu stays as the portable path for macOS/Metal, and for any machine where native Vulkan is unavailable.

A separate tech-debt cleanup runs first on this branch (dead code, raylib heritage, deprecated M22 fields). This doc
doesn't do that cleanup. Appendix A lists the debt noticed while writing it.

**Recommendation in one paragraph.**

- **Packages:**
  - **Vortice.Vulkan 3.4.0** (MIT, managed only, net10.0) for the binding.
  - **Vortice.VulkanMemoryAllocator 1.9.0** (MIT, managed plus VMA 3.4.0 natives) for memory.
  - **meshoptimizer v1.3** (MIT, vendored C, built by `build-natives.yml` like ufbx) for meshlets at import time.
- **Window, input and surface:** keep SDL3 for these, through `SDL_Vulkan_CreateSurface`. `Yeti.Backend.Vulkan`
  reuses `Yeti.Backend.Sdl3`'s platform, importers and shader toolchain through a project reference.
- **The contract v2:**
  - It is native first: a global bindless heap, buffer device addresses, push constants plus a per-frame constant
    ring, explicit pipelines (graphics, compute, mesh, ray tracing), direct command recording, and timestamps.
  - A render graph sits above it, in `Yeti.Backend`. Passes declare their reads and writes, and the graph derives the
    barriers and the transient resources.
- **GL and SDL_gpu don't implement v2 themselves.** One generic, backend-agnostic **portable adapter** implements the
  *portable tier* of v2 on top of the v1 device they already have. The renderer then has one code path, and the frozen
  backends get no new code.
- **Native parity first:** the native device also exposes the v1 contract through a temporary **v1 shim**, so today's
  renderer runs on native Vulkan at parity before anything moves. Features then move to v2 one at a time, and the shim
  is deleted when the last one has moved.
- **Split M23:**
  - **M23a:** native device, v1 shim at parity, contract v2, render graph, bindless, the core renderer moved to v2,
    meshlets with mesh shaders.
  - **M23b:** ray tracing (shadows, reflections, AO), ray-traced GI, VRS, the rest of the migration, shim deletion.
- **CI:** stays meaningful because `ubuntu-latest` (now Ubuntu 26.04, Mesa 26.2.4) runs lavapipe with Vulkan 1.4,
  mesh shaders, acceleration structures, ray queries and ray tracing pipelines under the validation layers. Only VRS
  is missing there.

---

## 1. What we start from

- **Device contract v1** (`IGpuDevice`/`ICommandList`, D-073, D-076 D3) is shaped by GL 3.3 and SDL_gpu:
  - 16 numbered texture units with a fixed table (`TextureUnits`: albedo 0, material 1–4, custom 5–11, IBL 12, …).
  - One merged std140 uniform block per program, written by member name. SDL3 binds at most 4 KB of it per stage
    (D-074 review).
  - Record-then-replay on SDL3, with uploads hoisted into a leading copy pass.
  - No timestamps on SDL3, so GPU cost is an A/B frame-time probe (D-076 D4).
  - No draw count from a buffer, and indirect `firstInstance` is 0.
- **Conventions:** C# works in GL clip space (`RlMatrix`, raylib's matrix code). SDL3 negates clip Y, fixes up z,
  inverts the front face and blits the window to the swapchain with a flip (D-074 addendum).
- **D-076 workarounds for SDL_gpu limits:**
  - each dependent dispatch gets its own compute pass;
  - `readonly image*` is rewritten to `texture*` + `texelFetch` (ShaderAbi 5);
  - motion data and last frame's bones live in textures on units 9/10, because of the 4 KB uniform limit;
  - volumetric fog uses storage buffer and texture slot 12, because every texture unit is taken;
  - indirect arguments live in their own buffer;
  - a written buffer has one consuming use in graphics;
  - storage buffers bind whole.
- **The renderer:** `src/Yeti.Client/Graphics` is about 41,000 lines in 115 files. **43 files** call the device. The
  biggest are `Renderer3D`, `PostProcessor`, `GpuParticles`, `FoliageKind`, `MeshDraw`, `Batch2D`, `LitShader`,
  `GpuFoliage`, `TerrainKind` and `FroxelFog`. The editor's `ImGuiRenderer`, `AssetInspector` and `DebugOverlayPlugin`
  call it too. Everything else in the renderer is CPU logic (culling, sorting, animation, LOD), and nothing outside
  rendering (ECS, net, physics, tools) touches the device.
- **Public shader API:** `Shader` assets are GLSL 330 surface shaders (`Material.Shader`, `Lighting.Shader`) and screen
  shaders (`PostEffect`, 2D draws). Custom renderables use texture units 5–11. That is a public contract
  (section 3.6).

## 2. Spike results: packages and a prototype

### 2.1 Vulkan binding

All facts were checked on 2026-12-20 against nuget.org and the repositories. Versions are at least two weeks old.

| Option | Version (published) | Licence | Targets | Size (managed) | Coverage | Loading | Verdict |
|---|---|---|---|---|---|---|---|
| **Vortice.Vulkan** ([nuget](https://www.nuget.org/packages/Vortice.Vulkan/3.4.0), [repo](https://github.com/amerkoleci/Vortice.Vulkan)) | **3.4.0** (2026-11-24); 3.3.0 2026-09-29, 3.2.x 2026-05 | MIT | net10.0, net11.0 | 1.69 MB, no natives, no dependencies | Headers **1.4.363** (`VK_HEADER_VERSION_COMPLETE`). Has every symbol checked: `vkCmdTraceRaysKHR`, `vkCmdBuildAccelerationStructuresKHR`, `vkGetRayTracingShaderGroupHandlesKHR`, `vkCmdDrawMeshTasks(IndirectCount)EXT`, `vkGetDescriptorSetLayoutSizeEXT`/`vkCmdBindDescriptorBuffersEXT`, `vkCmdSetFragmentShadingRateKHR`, `vkCmdPipelineBarrier2`, `vkQueueSubmit2`, `vkCmdBeginRendering`, `vkWaitSemaphores`, `vkCmdWriteTimestamp2`, `vkCmdBindIndexBuffer2`, `VkPhysicalDeviceVulkan14Features`, ray query features, and also **`VK_EXT_descriptor_heap`** | Per-instance and per-device dispatch tables (`VkInstanceApi`, `VkDeviceApi`) of `delegate* unmanaged` pointers, loaded once from `vkGetInstanceProcAddr`. No marshalling on pointer overloads | **Recommended** |
| Silk.NET.Vulkan ([nuget](https://www.nuget.org/packages/Silk.NET.Vulkan/2.23.0), [releases](https://github.com/dotnet/Silk.NET/releases)) | 2.23.0 (2026-01-23); 2.22.0 was 2024-11 | MIT | netstandard2.0/2.1, netcoreapp3.1, net5.0, ios/maccatalyst (no net10 build) | 3.25 MB + `.Extensions.KHR` 0.45 + `.Extensions.EXT` 0.37 + `Silk.NET.Core` | Same symbols, except no `VK_EXT_descriptor_heap` | One `Vk` object; extensions are separate classes from `TryGetDeviceExtension` | Fallback. 2.x is in maintenance while 3.0 is in preview, and there is **no 3.x Vulkan package on NuGet** yet |
| Evergine.Bindings.Vulkan ([nuget](https://www.nuget.org/packages/Evergine.Bindings.Vulkan)) | 2026.12.13.31 | MIT | **net11.0 only** | 1.1 MB | Current headers | Function pointers | **No:** no net10 build |
| Yeti's own generated bindings | n/a | n/a | n/a | about 1–2 MB generated | Whatever we generate from `vk.xml` | Our own | Only if Vortice is abandoned. The generator is weeks of work and a maintenance burden. Vortice's own generator is MIT, so we could fork it then |

**Maintenance risk.** Vortice.Vulkan has a single maintainer (Amer Koleci; 410 stars, 1 open issue, last push
2026-11-24). It has released steadily: four releases in 2026, keeping up with the Vulkan headers. This is the same
kind of risk the maintainer accepted for Glslang.NET. Our exposure is small, because only `Yeti.Backend.Vulkan` sees it
(`PrivateAssets="compile"`, rule 2).

### 2.2 Memory allocator

| Option | What | Licence | Ships | Verdict |
|---|---|---|---|---|
| **Vortice.VulkanMemoryAllocator 1.9.0** ([nuget](https://www.nuget.org/packages/Vortice.VulkanMemoryAllocator/1.9.0)) | C# binding plus native **VMA 3.4.0**, built in the Vortice repo at the package's commit `50e91b8` | MIT (binding); VMA MIT ([upstream](https://github.com/GPUOpen-LibrariesAndSDKs/VulkanMemoryAllocator), latest 3.5.0, 2026-10-26) | managed 36 KB; native `vma.dll` 205 KB (win-x64), `libvma.so` 162 KB (linux-x64), plus win-arm64, linux-arm64, osx and three android RIDs | **Recommended.** Proven allocator (defragmentation, budget queries through `VK_EXT_memory_budget`, dedicated allocations, BDA). Our RID-pruning target already handles packages with extra RIDs |
| VMA built by Yeti | vendored `vk_mem_alloc.h` + a C wrapper, built by `build-natives.yml` per RID (the ufbx route, D-075) | MIT | the same natives, built by us | Fallback if the package lags or breaks. Same licence, so it needs no new approval beyond "VMA" |
| Yeti's own sub-allocator | about 800–1,500 lines of C#: per memory type, large blocks, TLSF or buddy, dedicated allocations above a size | none | nothing | **Not now.** The renderer needs aliasing transients, budget tracking under 8 GB, and AS buffers with alignment rules. VMA gives all of that tested. Revisit only if the native library becomes a problem |

### 2.3 Meshlet builder (M23a step A7)

| Option | Licence | State | Verdict |
|---|---|---|---|
| **meshoptimizer v1.3** ([repo](https://github.com/zeux/meshoptimizer), released 2026-09-25, MIT, active: last push 2026-12-13), vendored C, built per RID by `build-natives.yml` with Yeti's own P/Invoke of about 6 functions (`meshopt_buildMeshlets`, `…Bound`, `meshopt_optimizeMeshlet`, `meshopt_computeMeshletBounds`, `meshopt_optimizeVertexCache`, and `meshopt_simplify` later for LODs) | MIT | The reference meshlet builder; also gives cone bounds for culling | **Recommended.** Used only by `Yeti.Import` at build time (like BCnEncoder), so the native never ships in a game unless it opts into runtime import. Follows the ufbx precedent |
| `Meshoptimizer.NET` 1.0.7 ([nuget](https://www.nuget.org/packages/Meshoptimizer.NET/1.0.7)) | MIT | One maintainer; last release 2025-08-27; binds only about 10 functions and **not** `meshopt_computeMeshletBounds`; net8.0; ships win-x64 and linux-x64 natives of an older meshoptimizer | **No** |
| A Yeti-owned C# builder | none | Greedy clustering plus cone bounds, about 500 lines | Fallback if the maintainer declines the native. Meshlet quality would be lower (worse culling, so more triangles drawn) |

### 2.4 Prototype on this machine

The prototype was a throwaway net10.0 console app in the scratchpad (deleted afterwards). It used Vortice.Vulkan 3.4.0
and Vortice.VulkanMemoryAllocator 1.9.0, plus the **already pinned** Glslang.NET 1.2.0, Vortice.SpirvCross 1.7.0 and
SDL3-CS 3.4.20. The GPU was an RTX 4060 Laptop with driver 560.94, which reports Vulkan **1.3.280** (so the baseline
is 1.3; 1.4 is optional).

| Check | Result |
|---|---|
| SDL3 window with `SDL_WINDOW_VULKAN`, `SDL_Vulkan_GetInstanceExtensions` (`VK_KHR_surface`, `VK_KHR_win32_surface`), `SDL_Vulkan_CreateSurface` on our own `VkInstance`, `SDL_Vulkan_GetPresentationSupport` | All OK: SDL3-CS exposes `VulkanCreateSurface`, `VulkanGetInstanceExtensions`, `VulkanGetPresentationSupport` and `VulkanDestroySurface` |
| `vkInitialize` + Vulkan 1.3 instance + device enumeration | OK. The NVIDIA dGPU and the Intel iGPU are both listed, so device selection must prefer the discrete GPU |
| Features on the RTX 4060 | descriptor indexing (runtime arrays, partially bound, update-after-bind, non-uniform indexing), BDA, timeline semaphores, `drawIndirectCount`, scalar block layout, dynamic rendering, synchronization2, maintenance4, acceleration structures, RT pipeline (+ trace rays indirect), ray query, mesh + task shaders, descriptor buffer, VRS (pipeline, primitive, attachment): **all true** |
| Limits | RT handle 32 B, base alignment 64, max recursion 31. Mesh: 256 vertices and 256 primitives max, preferred workgroup 32, task payload 16 KB. Bindless: **1,048,576** update-after-bind sampled images, storage buffers and samplers. VRS attachment texel 16×16. Device-local heap **7,957 MB** |
| Present modes | FIFO, FIFO relaxed, mailbox, immediate |
| Device creation with 1.3 + AS + RT pipeline + ray query + mesh + VRS + bindless + BDA | `Success` |
| VMA | Allocator created with BDA. A 64 MB buffer (storage + BDA + AS storage) was created and its device address read |
| AS sizing | A BLAS of 1 M triangles (fast trace, compactable): **66 MB** AS + **20 MB** build scratch, before compaction |
| Submit | `vkQueueSubmit2` signalling a timeline semaphore, then `vkWaitSemaphores`: OK |
| **GPU timestamps** | 64-bit, period 1 ns. `vkCmdWriteTimestamp2` around a 64 MB `vkCmdFillBuffer` measured **219 µs** |
| Call overhead | 100,000 `vkGetBufferDeviceAddress` calls took 0.7 ms and allocated 40 bytes in total (the harness's), so **no allocation per call** (rule 7) |
| Shaders (pinned Glslang.NET 1.2.0, target `Vulkan_1_3` / `SPV_1_6`; reflected with Vortice.SpirvCross 1.7.0) | **All compile, as SPIR-V 1.6:** raygen with `GL_EXT_ray_tracing` (reflects `AccelerationStructure` + `StorageImage`); closest hit with `GL_EXT_buffer_reference` + scalar layout (push constant); miss; task and mesh with `GL_EXT_mesh_shader` (execution models `TaskEXT`/`MeshEXT`); a bindless fragment shader with `GL_EXT_nonuniform_qualifier` (`sampler2D textures[]` reflects as a **runtime array**); compute with `GL_EXT_ray_query`; a vertex shader with `GL_EXT_fragment_shading_rate` (`gl_PrimitiveShadingRateEXT`); `GL_EXT_shader_realtime_clock`. First compile 66–82 ms (glslang init), the others 0–1 ms. Glslang.NET's enums include `Raygen`…`Callable`, `Task`, `Mesh`, `Vulkan_1_3` and `SPV_1_4`…`SPV_1_6` |
| Not checked (no LunarG SDK on this machine) | Validation layers. Only the Steam, OBS, EOS and NV Optimus implicit layers are present. Pipelines built from the RT and mesh SPIR-V were not created on the device. Both are step A2's first checks |

## 3. Decisions

### D1. Backends after M23 **(human: confirms the direction)**

| Backend | Contract | Status |
|---|---|---|
| **Native Vulkan** (`Yeti.Backend.Vulkan`, new) | v2, **full tier** | **Primary on Windows and Linux.** Planned as the default when the GPU has Vulkan 1.3 with the required features (D7), otherwise the SDL3 backend; opt-in at M23a's merge, the default flip deferred to M23b B0a (D-077, "Default backend, corrected") |
| SDL3 (`Yeti.Backend.Sdl3`) | v1 device, reached through the **portable adapter** (v2 portable tier) | Portable path: macOS/Metal (still experimental), and Vulkan machines below the native baseline. **Maintained but not extended:** bug fixes only, no new SDL_gpu-specific workarounds |
| raylib/GL 3.3 (`Yeti.Backend.Raylib`) | v1 device, reached through the portable adapter (graphics only) | **Frozen** (D2) |

### D2. What "GL is frozen" means concretely

- **No code changes in `Yeti.Backend.Raylib`** except bug fixes. GL still runs the 2D path, the low-end 3D path and its
  existing goldens (`m22-raylib`).
- **These M22 GL paths stay, unchanged in behaviour:**
  - Classic and PBR lighting with the uniform-array light selection (`LightSelection`; on GL, `ClusteredLightingMode`
    stays off)
  - IBL and probes
  - exposure by mip average, the tone mappers, bloom, GTAO/SSAO and DoF
  - CPU particles and CPU scatter
  - shadow maps
  - distance fog
  - MSAA and FXAA

  These are also the portable tier's paths on SDL3 when a feature is off.
- **New features never get a GL path.** This covers ray tracing, ray-traced GI, mesh shaders, meshlets, bindless, VRS,
  GPU timestamps, and anything else that needs the full tier. On GL and SDL3 they are off, with the one-warning rule
  from D-076 D1, and the game sees the M22 behaviour. Nothing new is written as a fallback: the fallback *is* the
  existing M22 path.
- **The renderer code still moves to v2** (D5). GL keeps running it because the portable adapter maps v2's portable
  tier onto GL's existing v1 device. The raylib goldens, run once per milestone, prove GL didn't change.
- **The adapter's limit on GL:** no compute and no storage. Portable-tier passes that need compute are skipped on
  devices without `GpuCaps.Compute`, exactly as M22's SDL3-only features are today.

### D3. SDL_gpu: adapter, not its own v2 implementation **(human)**

**Recommendation: SDL_gpu runs the v2 portable tier through a generic adapter over its existing v1 device.** It gets
no own v2 implementation, and it doesn't stay on v1 with a separate renderer path.

- **Why:**
  - It keeps **one renderer**.
  - If SDL3 kept only v1, every feature moved to v2 would need its v1 implementation kept alive for macOS, which means
    two renderers forever.
  - A direct SDL_gpu v2 implementation would duplicate the adapter's work for a backend we're no longer extending.
- **How it works:**
  - The adapter lives in `Yeti.Backend` (backend-agnostic, CI-testable on `RecordingDevice`).
  - It turns render-graph passes into v1 passes, and v2 bindings into v1 texture units and the v1 uniform block.
  - It derives what SDL_gpu needs from the graph's declared reads and writes. For example, it splits dependent
    dispatches into separate compute passes, which today is hand-written in each feature (D-076 S2/S6).
- **What it can't do on SDL_gpu:** bindless, draw counts from a buffer, mesh, ray tracing, VRS and timestamps.
  Features that need these are full-tier only.
- **Bindless materials on the portable tier:** the adapter resolves each draw's few material texture indices to units,
  through a per-draw lookup on the CPU. That costs as much as today's `BindTextures`, so it's no slower than now.
- **Alternatives:**
  - (a) SDL3 stays on v1 with frozen v1 renderer paths, the same as GL. That is cheapest for M23a, but the renderer
    forks.
  - (b) A direct v2 implementation on SDL_gpu: more work, no gain while macOS is experimental.

### D4. Contract v2 (internal, D-073 rules unchanged)

Everything stays `internal` and hidden from games (rule 2). v2 is a new set of interfaces in `Yeti.Backend/Gpu2`
(`IGpuDevice2`, `ICommandEncoder`), next to v1 until the migration ends.

**Conventions: Vulkan-native, no GL-isms.**

- Clip space is Y-down, depth 0..1, framebuffer row 0 at the top, and `gl_FragCoord` origin top-left.
- **Reverse-Z with an infinite far plane** is the default on the full tier (Q6). *Built in M23b B5c part 3 for perspective
  cameras, through GL-style matrices and the passes' inverted depth range ("B5 migration status" above).*
- C# builds projections in these conventions directly, with System.Numerics-style 0..1 depth and Y flipped in the
  projection. `RlMatrix` is no longer used by v2 code.
- v2 has no vertex z fix-up, no negated clip Y and no flipped blit: the full tier renders straight to the swapchain
  image, or to the HDR target and tone maps into it.
- The portable adapter converts for v1 backends. The v1 shader prelude applies a clip fix-up matrix, and screen-UV
  helpers flip for GL's layout. **The frozen backends pay that cost, not the primary one.**

**Resources:**

- **Buffers** have usages and a GPU address (BDA, full tier). Transient per-frame slices come from a host-visible ring.
  On GPUs with resizable BAR it's device-local host-visible; otherwise it's host memory. No copy pass is needed: on the
  full tier the GPU reads the ring directly.
- **Textures and views:** 2D, 2D arrays, 3D and **cubemaps**. Cubemaps are new; the octahedral IBL atlas can stay.
  Sampled, storage and attachment usages. A texture may be **both sampled and storage** (SDL's limit, D-076 S1, is gone
  on the full tier).
- **Samplers** are a small immutable set in the heap.

**Binding model:**

- **One global bindless heap** on the full tier. A descriptor set with update-after-bind and partially-bound runtime
  arrays: sampled images, storage images, samplers and storage buffers.
  - Textures and buffers are referred to **by 32-bit heap index**: `GpuTexture` → `HeapIndex`.
  - Materials hold indices. There are no texture units.
  - Classic descriptor indexing (Vulkan 1.2 core) is chosen over `VK_EXT_descriptor_buffer` or the new
    `VK_EXT_descriptor_heap`. It has the widest support (NVIDIA, AMD, Intel, lavapipe), the best validation-layer
    coverage, and Vortice binds all three if we later want to switch.
- **One pipeline layout engine-wide:**
  - set 0 is the heap;
  - set 1 is the frame and view constants, a uniform buffer with a dynamic offset into the frame ring;
  - **push constants, 128 B** (the guaranteed minimum), carry the per-draw words: a draw index or BDA, a material
    index, and pass parameters.
- **Per-draw and per-instance data** lives in storage buffers indexed by draw or instance ID (GPU-driven ready). That
  replaces the per-program merged uniform block, and with it the 4 KB budget, `LightUniformBudget`, and motion data in
  a texture.
- **Portable tier:** the same shader source compiles with a v1 prelude. Heap lookups become named samplers bound to
  units by the adapter, and constants become members of the v1 block. Section 3.5 covers shaders.

**Pipelines:**

- Graphics, compute, **mesh/task** and **ray tracing** (with a shader binding table helper), created through a
  persistent `VkPipelineCache`.
- The cache is stored next to the shader cache and keyed by the vendor, device and driver UUID from the cache header.
- Dynamic rendering, so there are no `VkRenderPass` objects.
- Extended dynamic state (core 1.3) for cull mode, depth test and write, and front face, which cuts down pipeline
  variants.

**Command encoding: direct, no replay.**

- **The full tier records straight into Vulkan command buffers**: a per-frame pool, reset when the frame's timeline
  value completes.
- **In-frame uploads** go into a separate per-frame "pre" command buffer, submitted before the main one on the same
  queue. This is the same hoisting SDL3 does, and legal under D-073's write-once rule, which stays and is still checked.
- **Barriers** come from the render graph (D5), never from feature code. Within a pass, the encoder tracks nothing.
- `ClearRect` becomes `vkCmdClearAttachments` with rects. There is no clear-quad pipeline, and the exact depth value is
  written.

**Synchronization:**

- One graphics queue for M23a. Async compute is in M23b's backlog, behind a measurement.
- **A timeline semaphore** counts frames and load batches. `FramesInFlight = 2`.
- Deferred destruction is keyed on timeline values, which replaces the frame counting.
- **The swapchain** has binary acquire semaphores, plus a present semaphore **per swapchain image** (the
  semaphore-reuse rule).
- **synchronization2** everywhere (`vkCmdPipelineBarrier2`, `vkQueueSubmit2`).
- **Present modes:** FIFO with vsync. Without vsync: mailbox, then immediate, as SDL3 does since M21.

**Queries:**

- **Timestamps** (`GpuCaps.TimestampQueries = true`): the render graph brackets every pass. Results are read the frame
  after the timeline value completes, with no wait.
- The profiler shows GPU time per pass, and `FrameTimeProbe` gains a GPU mode (D9).
- Pipeline statistics and occlusion queries: later, on demand.

**Capabilities (`GpuCaps2`), each probed at device creation:**

| Flag | Needs | RTX 4060 | lavapipe (Mesa 26.2) |
|---|---|---|---|
| `Bindless` | descriptor indexing: runtime arrays, partially bound, update-after-bind, non-uniform sampled indexing | yes | yes |
| `DeviceAddress` | `bufferDeviceAddress` | yes | yes |
| `DrawIndirectCount` | Vulkan 1.2 `drawIndirectCount` | yes | yes |
| `MeshShaders` | `VK_EXT_mesh_shader` (task + mesh) | yes | yes |
| `RayQuery` | `VK_KHR_acceleration_structure` + `VK_KHR_ray_query` | yes | yes |
| `RayTracingPipeline` | + `VK_KHR_ray_tracing_pipeline` | yes | yes |
| `VariableRateShading` | `VK_KHR_fragment_shading_rate` (attachment) | yes | **no** |
| `Timestamps` | `timestampComputeAndGraphics` + `timestampValidBits > 0` | yes | expected yes (A2 checks) |
| `MaxTextureSize`, `MaxMsaa` | real limits (SDL3 guessed 8192) | queried | queried |

**New operations:**

- **Acceleration structures:** `CreateBlas(geometry desc)` returns a handle with the AS buffer and compaction.
  `BuildBlas`/`RefitBlas` and `BuildTlas(instances slice)` are recorded in graph passes; `RefitBlas` serves skinned and
  deforming meshes, and `BuildTlas` rebuilds the TLAS each frame. Scratch memory comes from a transient arena.
- **Ray tracing pipelines and the SBT:** `CreateRayTracingPipeline(raygen, miss[], hit groups[])`, which builds the SBT
  with the reported handle size and alignment, and `TraceRays(width, height)`.
- **Mesh and task:** `CreateMeshPipeline`, `DrawMeshTasks(x, y, z)`, and `DrawMeshTasksIndirect(Count)`.
- **VRS:** a shading-rate attachment on a pass, plus `SetFragmentShadingRate(rate, combiners)`.

### D5. The render graph

It lives in `Yeti.Backend/Graph`: internal, backend-agnostic, and unit-tested without a GPU.

- **Passes** are graphics, compute, copy or ray tracing. Each declares the resources it **reads** and **writes**
  (texture views, buffer ranges) with a usage: sampled, storage, attachment, indirect, vertex, AS-build input,
  AS-read. The pass's work is a callback that gets an encoder.
- **Resources** are either **imported** (persistent: TAA history, the IBL atlas, shadow atlases, meshes) or
  **transient**: a description, created by the graph and aliased between passes whose lifetimes don't overlap
  (VMA aliasing, full tier). Transient aliasing is phase 2. Phase 1 pools transients by description, which is already
  an improvement over today's `RenderTargets`.
- **Compile, once per frame, with no allocations (rule 7):**
  1. cull passes whose outputs nobody reads
  2. keep declaration order (no reordering in M23)
  3. compute **image layout transitions and sync2 barriers** from read/write hazards (full tier)
  4. on the portable tier: split compute passes where SDL_gpu needs it, check D-073's write-once rule, and place
     `GenerateMipmaps`, copies and readbacks
  5. bracket passes with timestamps and debug labels
- **Debugging:**
  - `RecordingDevice` gains a graph validator: undeclared reads, writes after reads in the same pass, unused
    resources.
  - The editor's debug overlay shows the frame's graph, with per-pass GPU times on the full tier.
- **What it replaces:**
  - the hand-ordered passes in `Renderer3D` and `PostProcessor`
  - SDL3's clear-fold and window-pass planning
  - the per-feature "one compute pass per dependent dispatch" code
  - `RenderTargets`' manual lifetime tracking

  The SDL3 replay planner itself stays inside the frozen v1 device.

### D6. Migration: no big-bang rewrite

1. **Native device, v1 shim (A2–A3).**
   - `Yeti.Backend.Vulkan` implements v1 too, through a shim. Texture units become a per-draw descriptor set from a
     pool. The merged uniform block becomes a slice of the frame ring with a dynamic offset.
   - SDL's resource-set convention is kept, so **the SDL3 toolchain's SPIR-V is reused unchanged**: the same compiler,
     seed and cache.
   - Today's renderer runs on native Vulkan with no renderer changes. The proof is the goldens and the self-test at
     parity with SDL3 on the same GPU, plus the lavapipe CI job.
2. **Contract v2 and the graph (A4).**
   - v2, the render graph and the portable adapter are built, with recording-device validation.
   - The adapter is tested on `RecordingDevice`, and on SDL3 and GL through the device self-test.
   - At this point the native device implements both v1 (the shim) and v2 natively. Both share the same resources,
     because `GpuTexture` and `GpuBuffer` handles are the same objects.
3. **Frame skeleton on the graph (A6).**
   - `RenderPipeline`, `Renderer3D`'s camera loop, `WindowPass`, `PostProcessor` and `RenderTargets` become graph
     passes.
   - A feature that hasn't moved yet runs inside a graph pass as a **v1 island**: the pass hands its encoder to v1
     code through the shim (full tier) or straight to the v1 device (portable). Its declared reads and writes are
     written by hand for the island.
4. **Features move one at a time.** Each move is a self-contained change with its own tests:
   - it rewrites the feature's draws onto v2 (heap indices, per-draw storage, push constants), and
   - it ports the feature's shaders to the v2 interface.
   - **On the full tier, the move deletes that feature's SDL_gpu workaround:**

     | Workaround | When the feature moves to v2 |
     |---|---|
     | Per-dispatch compute passes (particles, foliage) | The graph's barriers replace them |
     | The `readonly image` rewrite (`Sdl3ShaderRewrites`, ShaderAbi 5) | Not used on v2; it remains in the SDL3 toolchain only |
     | Motion data and previous bones in textures (units 9/10) | A storage buffer indexed by draw |
     | Fog in storage slot 12 | A heap index |
     | Indirect arguments in their own buffer, and one graphics use per written buffer | Barriers handle both |
     | `LightUniformBudget` and the 4 KB clamp | Lights live in storage; clustered lighting on by default on the full tier |

   - **Suggested order** (the hot path first, because it carries the most draw calls):
     - **M23a:** `MeshDraw` + `LitShader` + `Models`/`Meshes` → shadows (`ShadowMap`, `DepthShaders`) → `Batch2D`/`TextRenderer`/`Batch3D` → sky/IBL → `PostProcessor` (+ Temporal) → `ClusteredLights` → terrain.
     - **M23b:** foliage → particles → fog → decals/impostors/LOD → trails/scatter → editor (`ImGuiRenderer`, `AssetInspector`, overlay).
5. **The v1 shim is deleted** when no v1 island is left (end of M23b). v1 then survives only as the internal
   interface of the two frozen backends, behind the adapter.
6. **Untouched:** ECS, simulation, net, physics, navigation, editor logic other than its three device files, tools,
   and the public renderer API (except D8).

### D7. Native baseline and selection **(human)**

- **Required:**
  - Vulkan **1.3** with dynamic rendering, synchronization2, timeline semaphores and maintenance4
  - descriptor indexing at the D4 level
  - BDA
  - `drawIndirectCount`

  Any Turing/RDNA1/Intel Xe-class GPU or newer has these, and so does lavapipe.
- **Optional, each a caps flag:** mesh shaders, ray query, RT pipeline, VRS, 1.4 extras.
- **Selection:**
  - `WindowConfig.Backend = null` picks native Vulkan on Windows and Linux when the baseline is met, and SDL3
    otherwise; on macOS it picks SDL3.
  - `--backend vulkan|sdl3|raylib` stays for testing.
  - The M21 crash guard (`LaunchGuard`, `settings/backend-pending`) covers a native backend that never presents: the
    next launch falls back to SDL3.
  - **This changes the default from raylib to native Vulkan** when it lands. It is a public behaviour change for games
    that pass no backend (Q4). It does not land at M23a's merge: the default stays raylib, and the flip is deferred to
    M23b B0a, once native is at or below SDL3 (D-077, "Default backend, corrected").
- **Device choice:** prefer the discrete GPU (the prototype saw an Intel iGPU too). `YETI_GPU` overrides it.

### D8. Shaders

- **The source language stays GLSL**, compiled by the same glslang and SPIRV-Cross (already approved and pinned).
  - **Full tier:** GLSL **460** targeting `Vulkan_1_3` / SPIR-V **1.6**, with `GL_EXT_nonuniform_qualifier`,
    `GL_EXT_buffer_reference`, `GL_EXT_scalar_block_layout`, `GL_EXT_mesh_shader`, `GL_EXT_ray_tracing`,
    `GL_EXT_ray_query` and `GL_EXT_fragment_shading_rate`. All were verified in 2.4.
  - **Portable tier:** the same source with the v1 prelude, compiled by today's toolchain (GLSL 330/450).
- **Shader interface v2:** a prelude `yeti.glsl` with:
  - `YetiFrame` and `YetiView` (set 1)
  - `yetiDraw()` (the per-draw record through push constant and storage)
  - `yetiTexture(index)` / `yetiSample(index, uv)` (the heap, or the adapter's units)
  - `yetiMaterial()`
  - the convention helpers (`yetiNdcToUv`, reverse-Z depth decode)

  Engine shaders are written only against the prelude, never against units or `texture0`.
- **The cache and the seed** gain the target profile in their key (ShaderAbi 6). The native backend has its own seed
  for the full-tier programs.
- **Public user shaders (Q5):**
  - GLSL 330 surface and screen shaders keep working through M23: on the full tier through the v1 shim, and after the
    shim is deleted through a compatibility prelude that maps `texture0` and units 5–11 to heap indices pushed per
    draw.
  - The v2 user interface (`yeti.glsl`) is documented in M23a.
  - v1 user shaders are deprecated in M23b and removed no earlier than M24, with a migration guide.

### D9. GPU cost readout

**Built (M23b B6, D-077's B6 addendum):** `GpuPassTimings` (rolling medians of the graph's pass times by name or
`prefix *` pattern), `FrameTimeProbe.Passes` and `FrameTimeProbeMode.GpuTime`, and the Showcase's per-feature cells and
GPU frame line.

- **Full tier:** every graph pass has a GPU time (`vkCmdWriteTimestamp2`, results read with no wait).
  `FrameTimeProbe` gets a `GpuTime` mode: it sums the passes a feature owns, with and without the feature, and labels
  the result **"GPU time"**.
- The showcase shows both numbers, and the cost of each new feature against its M22 fallback.
- **Portable tier:** unchanged; "frame time delta" (D-076 D4).

### D10. Project layout **(human)**

**Recommended: `Yeti.Backend.Vulkan` references `Yeti.Backend.Sdl3`, and the platform half isn't split out.**

- **What it reuses:**
  - `Sdl3Platform`, `Sdl3WindowSurface` and `Sdl3Input`. The window is already created with `SDL_WINDOW_VULKAN`.
  - `Sdl3Importers` (SharpGLTF, OBJ)
  - `Sdl3ShaderCompiler`, the cache and the seed
- **One seam:** `Sdl3Platform` takes an internal device factory, so `CreateDevice` makes either an `Sdl3GpuDevice` or
  a `VulkanDevice` on the same window. The Vulkan device creates its own instance with SDL's instance extensions and
  gets its surface from `SDL_Vulkan_CreateSurface`. On CI's offscreen driver, that is a `VK_EXT_headless_surface`
  surface.
- **Package:** `Yeti.Backend.Vulkan` has Vortice.Vulkan and Vortice.VulkanMemoryAllocator as `PrivateAssets="compile"`.
  Its only public surface is `VulkanBackend.Create()`. The RID-pruning `buildTransitive` target extends to `vma` natives.
- **Footprint:** about 2 MB more than SDL3 per RID (1.69 MB managed + 0.2 MB native).
- **Alternative:** split `Yeti.Backend.Sdl3` into `Yeti.Backend.Sdl3.Platform` (window, input, importers, shaders) and
  `Yeti.Backend.Sdl3` (the SDL_gpu device). It's cleaner, but it renames packages and churns the M20/M21 code for no
  user-visible gain. Do it later if raylib's audio and decoders ever leave the SDL3 backend.
- **Headless:** `check-headless.ps1` already rejects `Yeti.Backend*`. `check-sdk-boundary.ps1` adds `Vortice.Vulkan*`
  to the banned list for samples and games.

### D11. Platforms

- **Windows and Linux** (x64): native Vulkan is primary. The loader (`vulkan-1.dll`, `libvulkan.so.1`) comes with the
  GPU driver or the distribution. It is not shipped and not a dependency.
- **macOS:** no native Vulkan. MoltenVK's runtime guide lists no `VK_KHR_acceleration_structure`,
  `VK_KHR_ray_query`, `VK_KHR_ray_tracing_pipeline`, `VK_EXT_mesh_shader` or `VK_KHR_fragment_shading_rate`
  ([MoltenVK user guide](https://github.com/KhronosGroup/MoltenVK/blob/main/Docs/MoltenVK_Runtime_UserGuide.md),
  latest release v1.4.2, 2026-07-24). So macOS stays on SDL3/Metal at the portable tier, still experimental (D-075).
- **ARM64** Windows and Linux: the packages ship natives, but there's no CI or hardware. Out of scope.

## 4. CI without ray tracing hardware

**Facts** (checked 2026-12-20):

- **`ubuntu-latest` is now Ubuntu 26.04.** The migration rolled out from 2026-10-19 to 2026-11-19
  ([GitHub changelog](https://github.blog/changelog/2026-09-17-ubuntu-26-generally-available-and-latest-migration)).
  Our `sdl3-lavapipe` job uses `ubuntu-latest`.
- **Mesa in Ubuntu:**
  - 26.04 ships Mesa **26.2.4** in `resolute-updates` (26.0.3 at release).
  - 24.04 has **25.2.8** in `noble-updates` (24.0.5 at release).
  - Source: [Launchpad mesa](https://launchpad.net/ubuntu/+source/mesa).
- **Validation layers:** `vulkan-validationlayers` is **1.4.341** on 26.04, and **1.3.275** on 24.04
  ([Launchpad](https://launchpad.net/ubuntu/+source/vulkan-validationlayers)).
- **What lavapipe (`lvp`) supports**, from Mesa's `docs/features.txt` at
  [mesa-26.2.4](https://gitlab.freedesktop.org/mesa/mesa/-/blob/mesa-26.2.4/docs/features.txt). 25.2.8 matches it:

  | Feature | lavapipe |
  |---|---|
  | Vulkan 1.3, 1.4 | **yes** (all done) |
  | descriptor indexing, timeline semaphores, dynamic rendering, synchronization2 | **yes** |
  | `VK_EXT_mesh_shader` | **yes** (since Mesa 23.2, [relnotes](https://docs.mesa3d.org/relnotes/23.2.1.html)) |
  | `VK_KHR_acceleration_structure`, `VK_KHR_ray_query`, `VK_KHR_ray_tracing_pipeline` | **yes** (since Mesa 24.1) |
  | `VK_EXT_descriptor_buffer` | yes (not used, D4) |
  | `VK_KHR_fragment_shading_rate` | **no** |
  | `VK_EXT_descriptor_heap` | no (not used) |

**Proposal: keep CI meaningful in four layers.**

1. **No GPU (every job):**
   - render-graph unit tests (barriers, culling, transient pooling, compute-pass splitting, the write-once rule)
   - the portable adapter on `RecordingDevice` (v2 streams turned into v1 streams that pass `Validate`)
   - shader-suite compile tests for both tiers
   - meshlet-builder tests
2. **lavapipe + validation layers (the `sdl3-lavapipe` job, renamed `vulkan-lavapipe`):**
   - the **native device self-test**: base device, bindless, mesh/task, BLAS/TLAS build and refit, ray query, a tiny
     RT pipeline with an SBT, timestamps
   - the SDL3 self-test as today
   - one small Sandbox3D and one Showcase capture on native, compared run to run with the cross-backend tolerance,
     as today

   Fail on any validation error, including **synchronization validation** (`VK_LAYER_KHRONOS_validation` with
   `syncval` on), which checks the graph's barriers. Keep the sizes tiny (64×64 targets, a few thousand triangles):
   lavapipe's RT is a CPU BVH.
3. **Device tests that skip without the feature:** VRS tests report **skipped** on lavapipe (the M21 macOS precedent),
   never pass silently. The capability matrix in the docs says what CI covers.
4. **A human check on an RT GPU, once per milestone:**
   - the maintainer's RTX 4060 Laptop: native self-test, goldens, showcase with every toggle, a GPU-time readout, plus VRS
   - with the LunarG SDK installed for local validation (a tool, not a dependency)
   - **The NVIDIA driver here is 560.94 (Vulkan 1.3.280).** Updating it before the check is recommended but not
     required.

**Pin the runner explicitly** (`ubuntu-26.04`), so a later `ubuntu-latest` move can't change Mesa underneath the
goldens.

## 5. Steps

### M23a: renderer v2 foundation, native device, bindless, meshlets

The tech-debt cleanup (orchestrator, separate) comes first. Then:

| Step | What | Main files | Depends | ∥ |
|---|---|---|---|---|
| A1 | **Pins and skeleton.** Approved packages in `Directory.Packages.props` (via qa-engineer); `Yeti.Backend.Vulkan` csproj, `VulkanBackend.Create()`, RID pruning for `vma`; the `Sdl3Platform` device-factory seam; meshoptimizer vendored into `native/` with the `build-natives.yml` job; boundary/headless scripts | csproj, props, `native/meshoptimizer`, `tools/check-*.ps1` | approvals | |
| A2 | **Native device core.** Instance and device (discrete preferred, caps probe), VMA, queues, timeline semaphore and frames in flight, swapchain (present modes, resize, per-image semaphores), sync2, dynamic rendering, pipeline cache on disk, debug utils and validation routed to the app log, deferred destruction, load-time upload batches, readback, timestamps. A device fake for unit tests (the `ISdlGpu` precedent) | `Yeti.Backend.Vulkan/Device/*` | A1 | ∥ A4 |
| A3 | **v1 shim at parity.** Texture units as per-draw sets, the uniform block in the ring, SDL3's SPIR-V reused, `ClearRect` with `vkCmdClearAttachments`, MSAA resolve, the window pass. **Proof:** `DeviceSelfTest` on native; every golden compared native vs SDL3 on this machine within the D-074 tolerance; the Forest `--smoke-flow`; the editor on native; the lavapipe job with validation | `Yeti.Backend.Vulkan/V1Shim/*`, CI | A2 | |
| A4 | **Contract v2, the render graph and the portable adapter.** `IGpuDevice2`/`ICommandEncoder`, `GpuCaps2`, `Graph` (declare, compile, barriers, pooled transients, timestamps), the graph validator, the adapter onto v1 (pass mapping, compute splitting, binding mapping, convention fix-up). Tests on `RecordingDevice` | `Yeti.Backend/Gpu2/*`, `Yeti.Backend/Graph/*`, tests | A1 | ∥ A2 |
| A5 | **Bindless and shader interface v2.** The heap (update-after-bind, free list, `HeapIndex` on textures and buffers), the fixed pipeline layout, push constants, the frame ring; `yeti.glsl`, both preludes, the toolchain profile (460/SPIR-V 1.6), ShaderAbi 6; Vulkan-native conventions and reverse-Z on the full tier | `Yeti.Backend.Vulkan/V2/*`, `Yeti.Backend.Sdl3/Shaders` (profile), `Yeti.Client/Graphics/Shaders/yeti.glsl` | A3, A4 | |
| A6 | **Frame skeleton and the core on v2.** The graph drives cameras, the window pass, post and targets (v1 islands allowed). Moved: mesh draw and lit (per-draw storage, material indices, clustered lights by default on the full tier), shadows, 2D/text/3D batches, sky/IBL, post + temporal, terrain. Their full-tier workarounds are deleted (D6). The raylib and SDL3 goldens must not change | `Yeti.Client/Graphics/*` | A5 | 2 worktrees: (lit, shadows, terrain) ∥ (batches, sky, post) |
| A7 | **GPU-driven meshlets.** Meshlets and cone bounds at import (`Yeti.Import`, meshoptimizer), a meshlet stream in the model format; a task shader (frustum, cone and Hi-Z culling with last frame's depth, as M22's foliage does) plus a mesh shader; when there are no mesh shaders but `DrawIndirectCount` exists: compute culling + `vkCmdDrawIndexedIndirectCount`; on the portable tier: today's path. Opt-in per model (`MeshletRendering` setting, default Auto = full tier) | `Yeti.Import/Meshlets`, `Yeti.Client/Graphics/Meshlets/*` | A6 (lit on v2) | ∥ late A6 |
| A8 | **Proof, docs, review, PR.** The checks listed below, run once each; DocFX guides (backends and choosing one, the capability matrix by GPU, shader interface v2, user-shader migration); the D-077 addendum; review; PR | docs, CI | all | |

**Order:** `A1 → {A2 ∥ A4} → A3 → A5 → A6 → A7 → A8`. At most 2 worktrees at a time (A2 and A4 touch disjoint
projects; A6 splits by feature folder).

### M23b: ray tracing, GI, VRS, finishing the migration

| Step | What | Depends |
|---|---|---|
| B1 | **Acceleration structures.** A BLAS per mesh (compacted, built at load in budgeted batches), a TLAS per frame from the render queue, refit for skinned and moving objects, the AS memory budget (D-076 quality tiers) | M23a |
| B2 | **Ray-traced shadows** (ray query in a compute pass, the directional and local lights, soft shadows with blue noise, denoised), **reflections** (RT pipeline, rough-reflection fallback to the probes), **AO** (short rays). The M22 shadow maps, SSR and GTAO are the fallbacks; each has a toggle and a GPU time | B1 |
| B3 | **Ray-traced GI:** one diffuse bounce into a world-space probe or radiance cache (DDGI-style irradiance probes with visibility), temporally accumulated and spatially denoised. The goal is the Showcase/Forest dawn | B2 |
| B4 | **VRS:** a shading-rate image built in compute from fog density, motion and the screen edges, with a game hook (`ShadingRateSource`); per-draw rates for the sky and particles | M23a (independent) |
| B5 | **Rest of the migration:** foliage, particles, fog, decals, impostors, LOD, trails, scatter, editor. The SDL3 workarounds disappear on the full tier. **The v1 shim is deleted.** v1 user shaders are deprecated | M23a |
| B6 | **Showcase:** each feature toggles live, with **GPU time** beside its fallback; a pitch-deck update | B2–B4 |
| B7 | **Proof, docs, review, PR,** the maintainer check on the RTX 4060 | all |

**Parallel work:** B4 and B5 run alongside B1–B3 in separate worktrees. B5 can itself split by feature folder.

### Verification budget (AGENTS.md: each check runs once)

- **Specialists:** `dotnet build Yeti.slnx` (0 warnings) and their own new or changed tests with `--filter`. No goldens,
  smoke, bench or full suite per step.
- **Once per milestone (A8, B7):**
  - the full suite and `dotnet format --verify-no-changes`
  - raylib goldens (unchanged: GL is frozen)
  - SDL3 goldens (unchanged)
  - **native vs SDL3** goldens on this machine (tolerance)
  - the Forest `--smoke-flow` on native
  - `DeviceSelfTest` on all three backends
  - the editor smoke on native
  - **one** bench round (at most 8 interleaved pairs): Forest native vs SDL3, recorded with no gate in M23a; in M23b
    the gate is "native ≤ SDL3"
  - the lavapipe job
  - `dotnet pack`
  - the maintainer's RT check (B7)
- **Re-runs** only after a real failure that was fixed. Known noise goes in `yeti-goldens/README.md`.

## 6. Risks

1. **Scope.** v2 plus a graph plus a migration plus RT, GI and VRS is two milestones of work, so propose the split
   (Q1). M23a alone is roughly the size of M20.
2. **Synchronization bugs.** Wrong barriers show up as flicker on one vendor and nothing on another.
   - **Mitigation:** barriers come only from the graph, never hand-written; synchronization validation runs on
     lavapipe in CI; Debug builds run the validation layers locally (install the LunarG SDK).
3. **Validation without RT hardware in CI.** lavapipe's RT is a reference implementation, so CI proves correctness at
   tiny sizes, not performance or driver quirks. NVIDIA's RT driver paths are covered only by the maintainer's check. AMD
   and Intel aren't covered at all: the docs' capability matrix will say "tested on NVIDIA (Ada) and lavapipe".
4. **8 GB VRAM on the laptop.**
   - At the measurements here (66 MB AS + 20 MB scratch per 1 M triangles before compaction), Forest's BLASes, the
     TLAS, the RT targets, GI probes and the history buffers fit, but only with a budget.
   - **Mitigation:**
     - compacted BLASes
     - a TLAS over impostors and LODs, not full foliage geometry
     - `VK_EXT_memory_budget` through VMA, with the quality tier lowering RT resolution (half-resolution reflections
       and GI)
     - a hard cap that turns RT off with one warning
5. **Driver age.** The maintainer's driver (560.94) is Vulkan 1.3; 1.4 features stay optional. Old drivers have known RT
   bugs, so recommend updating before B7.
6. **The portable adapter's fidelity.** If the adapter drifts, GL and SDL3 output changes.
   - **Mitigation:** the raylib and SDL3 goldens stay the guard, the adapter has command-stream snapshot tests, and
     A6's rule is that those goldens must not change.
7. **Dual paths during migration.** v1 islands and shimmed code coexist with v2 until B5. **Mitigation:** an
   explicit list in the roadmap; the shim is deleted in B5; no new code uses v1.
8. **Maintainer risk** for Vortice.Vulkan and VMA. **Mitigation:**
   - Vortice is MIT, so we can fork it, or fork its generator.
   - VMA can be built by us (2.2).
   - Silk.NET 2.23 is a tested fallback for the binding.
9. **Public changes:** the default backend becomes native Vulkan (Q4; deferred from M23a's merge to M23b B0a, the default stays raylib until then), and v1 user shaders become deprecated (Q5).
   Both are deliberate and documented. Reverse-Z (Q6) changes depth-derived effects slightly, so the full-tier goldens
   are re-baselined once, after the maintainer looks.

## 7. Decisions for the maintainer

### 7.1 New dependencies (AGENTS rule 8)

| # | Name | Version | Licence | Ships | Why |
|---|---|---|---|---|---|
| A1 | **Vortice.Vulkan** | **3.4.0** (2026-11-24) | MIT | Managed only (1.69 MB, net10.0). No natives: the Vulkan loader comes from the driver | The Vulkan binding for `Yeti.Backend.Vulkan`. Covers Vulkan 1.4.363 and every extension M23 needs, through function-pointer tables with no per-call allocations |
| A2 | **Vortice.VulkanMemoryAllocator** | **1.9.0** (2026-11-24) | MIT; it wraps **VMA 3.4.0** (MIT, AMD) | Managed 36 KB + native `vma.dll` 205 KB (win-x64) / `libvma.so` 162 KB (linux-x64); other RIDs are pruned by our `buildTransitive` target | GPU memory allocation: sub-allocation, aliasing of transient targets, budget queries for the 8 GB laptop, BDA and AS buffers |
| A3 | **meshoptimizer** | **v1.3** (2026-09-25) | MIT | Vendored C source, built per RID by `build-natives.yml` (the ufbx route); native only in `Yeti.Import` (build time), never in a published game unless it opts into runtime import | Meshlet building and cone bounds for mesh-shader rendering (A7); later LOD simplification |
| (tools) | Mesa lavapipe 26.2.4 and the Khronos validation layers 1.4.341, from Ubuntu 26.04's apt; the LunarG Vulkan SDK on the maintainer's machine | n/a | MIT / Apache-2.0 | CI and dev tools, not shipped | Already accepted as CI tools in M20 (D-074 Q3); listed again because the job now covers the native device |

### 7.2 Questions

| # | Question | Recommendation |
|---|---|---|
| Q1 | **Split M23** into M23a (native device + v1 shim at parity, contract v2 + render graph + portable adapter, bindless + shader interface v2, the core renderer on v2, meshlets and mesh shaders) and M23b (RT shadows, reflections and AO; RT GI; VRS; the rest of the migration and shim deletion; showcase) | **Yes.** M23a delivers the architecture and is mergeable on its own; M23b is features on top of it. Each gets its own PR, golden pass and human check |
| Q2 | **Approve A1–A3** (7.1) | **Approve all three.** Fallbacks: Silk.NET.Vulkan 2.23.0 for A1 (MIT; needs its own approval); VMA built by us for A2 (no new licence); a Yeti-owned C# meshlet builder for A3 (lower quality, no dependency) |
| Q3 | **SDL_gpu and GL through one generic portable adapter** (v2's portable tier mapped onto their existing v1 devices), rather than SDL3 keeping v1 with its own renderer paths, or a direct SDL_gpu v2 implementation (D3) | **The adapter.** One renderer, no new code in the frozen backends, and the SDL_gpu workarounds become the adapter's job instead of every feature's |
| Q4 | **Default backend:** `WindowConfig.Backend = null` picks native Vulkan on Windows and Linux when the baseline is met, and SDL3 otherwise; macOS gets SDL3; raylib only on request. Today the default is raylib | **Yes, from M23a's merge**, after A3's parity proof. The crash guard falls back to SDL3. Templates and samples need no change. *Amended (2026-12-21): the default stays raylib at M23a's merge; the flip is deferred to M23b B0a, once native is at or below SDL3 (D-077, "Default backend, corrected"). Landed in B0a (2026-12-21).* |
| Q5 | **Public user shaders:** keep GLSL 330 surface and screen shaders (units 5–11, `texture0`) working through M23 (the shim, then a compatibility prelude); document shader interface v2 in M23a; deprecate v1 user shaders in M23b; remove them no earlier than M24 | **Yes.** No game breaks in M23, and the migration guide ships with the deprecation |
| Q6 | **Reverse-Z with an infinite far plane** on the full tier (GL and SDL3 keep standard depth through the adapter) | **Yes.** It's the standard for large outdoor scenes and fixes far-depth precision in Forest. The cost is a one-time golden re-baseline of the native captures after the maintainer looks |
| Q7 | **Native baseline:** Vulkan 1.3 + descriptor indexing + BDA + `drawIndirectCount` required; mesh, RT and VRS optional (D7) | **Yes.** Turing/RDNA1/Xe and newer, and lavapipe, all qualify; older GPUs get SDL3 |
| Q8 | **Project layout:** `Yeti.Backend.Vulkan` references `Yeti.Backend.Sdl3` for its platform, importers and shader toolchain, with an internal device-factory seam (D10), rather than splitting `Yeti.Backend.Sdl3` | **Reference, don't split,** for M23. Revisit the split if the SDL3 backend stops needing raylib for audio and decoders |
| Q9 | **CI:** pin the lavapipe job to `ubuntu-26.04`, rename it `vulkan-lavapipe`, run the native self-test (including mesh, AS, ray query and RT pipeline) with synchronization validation; VRS tests report skipped; RT quality and performance are checked by the maintainer on the RTX 4060 once per milestone | **Yes** (section 4) |
| Q10 | **Bindless mechanism:** classic descriptor indexing (one update-after-bind set), not `VK_EXT_descriptor_buffer` or `VK_EXT_descriptor_heap` | **Descriptor indexing.** It's Vulkan 1.2 core, runs everywhere including lavapipe, and has the best validation coverage. Revisit descriptor heaps when drivers and lavapipe have them |

### 7.3 Proposed D-077 (for the orchestrator)

**D-077: Renderer v2 on native Vulkan (M23).** Design: `docs/design/native-vulkan.md`.

- **Backends:**
  - Native Vulkan (`Yeti.Backend.Vulkan`) is the primary backend on Windows and Linux, at contract v2's full tier.
  - SDL3 is the portable path (macOS/Metal, and GPUs below the native baseline) at the portable tier.
  - raylib/GL 3.3 is frozen at the portable tier, graphics only.
  - New features have no GL or SDL3 path: they fall back to the M22 behaviour.
- **Contract v2** (internal):
  - Vulkan-native conventions with reverse-Z
  - a global bindless heap, BDA, one pipeline layout (heap, frame/view constants, 128 B of push constants), per-draw
    data in storage
  - graphics, compute, mesh and RT pipelines, with a persistent pipeline cache
  - direct recording, with in-frame uploads in a pre-command buffer
  - a timeline semaphore with 2 frames in flight, sync2, dynamic rendering
  - timestamps
- **Render graph** in `Yeti.Backend/Graph`: declared reads and writes; derived barriers, transients, compute splitting
  and timestamps; validated in CI.
- **Migration:** the native device also implements v1 through a temporary shim (parity first). A generic adapter runs
  v2's portable tier on the v1 devices. Features move one at a time, and their SDL_gpu workarounds are deleted on the
  full tier. The shim is removed at the end of M23b.
- **Packages:** Vortice.Vulkan 3.4.0, Vortice.VulkanMemoryAllocator 1.9.0 (VMA 3.4.0), meshoptimizer v1.3 (vendored,
  build time).
- **CI:** lavapipe on `ubuntu-26.04` (Mesa 26.2.4: Vulkan 1.4, mesh, AS, ray query, RT pipeline; no VRS) with
  validation and synchronization validation, plus the maintainer's RTX 4060 check per milestone.

---

## Appendix A: technical debt noticed (for the separate cleanup; not done here)

- **`RlMatrix.cs`** in `Yeti.Client/Graphics`, used by `Batch2D`, `Batch3D`, `LineQuads`, `Shapes2D`, `RenderPipeline`
  and the editor's `ImGuiRenderer`, plus `RlMath.cs` in `Yeti.Backend.Sdl3/Import` (raylib's math ported for importer
  parity). v2 code shouldn't use either. The importer's copy can stay until the importers are retired.
- **The `TextureUnits` table** (`Yeti.Backend/Gpu/Uniforms.cs`, used at 21 sites in 10 files) and the unit
  conventions it carries: custom 5–11, IBL 12, motion 9/10, SSR 11. All of it goes away on v2 (D4), so the cleanup
  shouldn't extend it.
- **`GpuInterop`** is still a process-wide static device ("transitional until S11" in D-073's S4 addendum). Under v2 the
  device and graph should be an app resource. That's worth a note, but not part of the cleanup unless it's cheap.
- **`RaylibInputPlugin`** (`[Obsolete]` since M20) and **`WindowConfig.Msaa`** (`[Obsolete]`) are candidates for removal.
- **`Yeti.Backend.Sdl3` depends on `Yeti.Backend.Raylib`** for audio and the image/font decoders. Through
  `libraylib.so`, that makes the SDL3 and future native backends need `libX11.so.6` on Linux. A raylib-free audio and
  decoder path is a later milestone, but it's the main reason D10 doesn't split the SDL3 project yet.
- **`Sdl3GpuDevice` assumes `MaxTextureSize = 8192`** (SDL 3.4 can't query it). That's fine for the frozen portable
  path; the native device queries the real limit.
- **`Sdl3ShaderRewrites`** (the `readonly image` rewrite, ShaderAbi 5) and the per-dispatch compute passes are
  SDL_gpu-only workarounds. Keep them in the SDL3 toolchain; don't copy them into shared code.
- **`LightUniformBudget` and the 4 KB per-stage clamp** become portable-tier only.
