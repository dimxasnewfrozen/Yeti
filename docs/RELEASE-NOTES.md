# Release notes

Yeti is in preview (`0.1.0-preview`), so public API can still be removed. Each removal or deprecation is listed here.

## Unreleased (M23a)

### Removed public API

- **`WindowConfig.Msaa`** (obsolete since M20). Use `WindowConfig.MsaaSamples`: `Msaa = true` was `MsaaSamples = 4`, and `false` was `0`.
- **`Yeti.Client.Input.RaylibInputPlugin`** (obsolete since M20). `ClientPlugin` now adds `InputBackendPlugin` on every backend, raylib included, so `app.HasPlugin<RaylibInputPlugin>()` becomes `app.HasPlugin<InputBackendPlugin>()`. Games that add the input plugin themselves use `new InputBackendPlugin()`, with the same `ReadTouch` setting.

### Deprecated

- **`PostProcess.Ssao` and the `Ssao` struct** are `[Obsolete]`. Use `PostProcess.AmbientOcclusion` with `Method = AmbientOcclusionMethod.Ssao`, which runs the same SSAO. Set `Radius` explicitly to keep a tuned look, because the old default was 0.5 m and the new one is 0.6 m; the other defaults are the same. The field still works, so scenes that save it keep loading and rendering, but it runs only while `AmbientOcclusion` is off. The default blur sharpness is now `AmbientOcclusion.DefaultBlurSharpness` (`Ssao.DefaultBlurSharpness` equals it).
- **The pre-cascade shadow uniforms** `lightVP`, `shadowTexel`, `shadowDepthBias` and `shadowNormalBias` in custom surface shaders. No built-in shader reads them. They are still set for now, and go away with the next shader interface. Use the cascade uniforms (`cascadeVP`, `cascadeRect`, `cascadeBias`, ...) or `yeti_lighting.glsl`'s `yetiDirectionalShadow`.

### Behaviour changes

- On raylib, the input plugin `ClientPlugin` adds is now `InputBackendPlugin` itself rather than its `RaylibInputPlugin` subclass. Input behaves the same.
- GPU skinning keeps last frame's bone texture (for motion vectors) only where TAA or SSR can run, instead of on every device with compute. Rendering is unchanged.

### Documentation

- `WindowConfig.MsaaSamples`: SDL3 supports 2, 4 and 8 samples; only raylib turns any positive value into 4x.
- The texture-unit notes now match the engine's table: the built-in lit shader reads its PBR maps on units 1–5, and a custom program gets 5–8.
- Public API docs no longer carry internal milestone and step labels.
