# Release notes

Yeti is in preview (`0.1.0-preview`), so public API can still be removed. Each removal or deprecation is listed here.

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
  `YETI_DEBUG_NO_FRAME_GRAPH`, `YETI_DEBUG_NO_V2*`, `YETI_DEBUG_NO_MESHLETS` and `YETI_DEBUG_MESHLET_STATS`
  ([Debug switches](guides/backends.md#debug-switches)).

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
