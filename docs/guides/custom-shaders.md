# Custom shaders

This guide covers **surface shaders**, which replace the lighting of a material, and the texture units and includes they share with the engine. For full-screen effects see [Screen shaders](post-processing.md#screen-shaders). Shaders are client code: load them in your **client** project.

## Surface shaders

A **surface shader** replaces the lighting for one material (`Material.Shader`), one model (`ModelRenderer.Shader`), or everything (`Lighting.Shader`). Load it with `Shaders.LoadSurface`:

```csharp
var material = new Material(new Color(90, 170, 255));
material.Shader = a.Resources.Get<Shaders>().LoadSurface("wavy.frag");  // uses wavy.vert too, if it exists
material.Uniforms.Set("height", 0.2f);                                  // your own uniforms: up to 4
```

It's a GLSL fragment shader (shader interface v2, or the deprecated GLSL 330; see below), with an optional vertex shader of the same name ending in `.vert`. The engine fills in the camera, lights, shadows and fog. Rather than declaring all of those, **include the engine's helpers** right after the `#version` line:

- **`yeti_lighting.glsl`** (for the `.frag`) declares every light, shadow and fog uniform, and gives you `yetiLight(albedo, position, normal)` (ambient plus every light, with shadows), `yetiLightPbr(albedo, metallic, roughness, occlusion, position, normal)` (the same with PBR inputs; `yetiLight` is it for a dielectric of roughness 0.8), `yetiFog(color, position)` and `yetiFacingNormal(normal)`. Both lighting functions follow `Lighting.Model`, image-based lighting, the probes, the light clusters and the volumetric fog, so your shader gets all of it.
- **`yeti_vertex.glsl`** (for the `.vert`) declares the matrices and the instancing attributes, and gives you `yetiDeform`, `yetiModelMatrix()`, `yetiNormalMatrix()`, `yetiInstanceColor()` and `yetiClipPosition(position, world)`.
- **`yeti_platform.glsl`** (any shader; `yeti_lighting.glsl` already includes it) holds the coordinate conventions of the GPU backend: `yetiFragCoord()` (the fragment's window position with the origin at the lower left, like GL's `gl_FragCoord`), `yetiFrontFacing()` (`gl_FrontFacing`, corrected for off-screen passes, where Y is flipped), `yetiNdcToUv(ndc)`, `yetiDepth(d)` (a value read from `shadowMap` or another depth texture as standard depth, near 0 and far 1; a perspective camera's far plane is at infinity on native Vulkan, see [Choosing a backend](backends.md#shaders-on-native-vulkan)) and the `flipFacing` uniform. Use the helpers rather than raw `gl_FragCoord`, `gl_FrontFacing` or depth values: the native Vulkan backend draws the window flipped, like an off-screen target, and stores depth reversed (reverse-Z), and the helpers hide both. On raylib and SDL3 they are exactly the raw values. SDL3 has a few rules of its own (each stage reads at most 4 KB of uniforms, sampler arrays take constant indices): see [Choosing a backend](backends.md#shaders-on-sdl3).

**Write new shaders in shader interface v2**: `#version 460`, parameters declared with `YETI_UNIFORM(type, name)` and
`YETI_TEXTURE(name)`, and an own vertex shader's clip position through `yetiClip(...)` (or `yetiClipPosition`). Shaders
in plain GLSL 330 are deprecated: they still work on every backend and log a warning once.
[Migrating your shaders](shader-migration.md) shows the changes with before and after examples.

**Depth and window position on native Vulkan.** That backend stores depth reversed and draws the window top row first.
`yetiDepth` and `yetiFragCoord()` hide both, so a shader that reads raw `gl_FragCoord` or raw depth values is wrong there
and right elsewhere ([Choosing a backend](backends.md#shaders-on-native-vulkan)).

## Texture units

A sampler reads the unit the engine binds for its name, the same on every backend, native Vulkan included (the engine sets each sampler's unit once, when the shader links):

| Unit | Sampler | What |
|---:|---|---|
| 0 | `texture0` | the material's texture (`Material.Texture`; white when none) |
| 1..4 | your own `sampler2D`s | `MaterialUniforms` textures, in the order your shader declares them. The built-in lit shader reads its PBR maps on 1..5 instead (1 metalness, 2 normal, 3 roughness, 4 occlusion, 5 emission) |
| 5..8 | | free for a custom program's own textures (the sky borrows 5..10 while it draws, before the scene; decals bind 0..2 for their own draws) |
| 9 | `yetiMotionData` | Vulkan and SDL3: last frame's matrices for motion vectors, bound while a camera uses TAA or SSR (`yeti_vertex.glsl`) |
| 10 | `yetiPrevBones` | Vulkan and SDL3: last frame's bones, for skinned motion vectors (`yeti_vertex.glsl`) |
| 11 | `yetiSsr` | Vulkan and SDL3: last frame's screen-space reflections (the built-in `lit.frag`) |
| 12 | `yetiIbl` | the image-based lighting atlas, the sky's and the probes' light (`yeti_lighting.glsl`) |
| 13 | `yetiBones` | the GPU skinning bone texture (`yeti_vertex.glsl`) |
| 14 | `shadowMap` | the directional shadow atlas (`yeti_lighting.glsl`) |
| 15 | `localShadowMap` | the spot and point shadow atlas (`yeti_lighting.glsl`) |

Keep your own textures on 5..8. Units 9..11 are only bound while a camera uses temporal anti-aliasing or reflections, but the lit shaders read them then.

**Storage slots (SDL3).** On the SDL3 backend `yeti_lighting.glsl` also reads storage buffers **12..15** (12 the volumetric fog's view header, 13..15 the light clusters) and storage texture **12** (the fog volume). The engine binds placeholders when the features are off, so those slots are always taken. Your GLSL 330 shaders can't declare storage buffers, so this only matters if an engine extension of yours adds some: keep them below 12.

Vertex inputs have fixed locations too: `vertexPosition` 0, `vertexTexCoord` 1, `vertexNormal` 2, `vertexColor` 3, `vertexTangent` 4, `vertexTexCoord2` 5, `vertexBoneIndices` 6, `vertexBoneWeights` 7, `instanceTransform` 10..13, `instanceColor` 14, `instanceBoneOffset` 15.

## A complete example

A pair, `wavy.frag` and `wavy.vert`, that ripples a surface and still gets the engine's lighting, shadows, fog, instancing and skinning:

```glsl
#version 460
// wavy.vert
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

YETI_UNIFORM(float, time)
YETI_UNIFORM(float, height)   // a material uniform

out vec3 fragPosition;
out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vertexNormal;
    yetiDeform(position, normal);              // first, in object space: the skinning hook
    vec4 world = yetiModelMatrix() * vec4(position, 1.0);
    world.y += height * sin(time * 3.0 + world.x);
    fragPosition = world.xyz;
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor * yetiInstanceColor();
    fragNormal = normalize(yetiNormalMatrix() * normal);
    gl_Position = yetiClip(matProjection * (matView * world));
}
```

```glsl
#version 460
// wavy.frag
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

YETI_TEXTURE(texture0)
YETI_UNIFORM(vec4, colDiffuse)

out vec4 finalColor;

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    vec3 color = yetiLight(albedo.rgb, fragPosition, yetiFacingNormal(fragNormal));
    finalColor = vec4(yetiFog(color, fragPosition), albedo.a);
}
```

The rules that make a `.vert` work everywhere:

- **Shadows.** The engine compiles your `.vert` a second time with `#define SHADOW_PASS 1` and a depth-only fragment shader, so moving vertices cast matching shadows. Code that only makes sense for colour can go inside `#ifndef SHADOW_PASS`.
- **Instancing.** Take the model matrix from `yetiModelMatrix()` and the tint from `yetiInstanceColor()`, and build `gl_Position` from the world position (as above, or with `yetiClipPosition`). A `.vert` that does its own `mvp * position` still draws correctly, but one renderer at a time.
- **GPU skinning.** Call `yetiDeform(position, normal)` on the object-space position and normal, before the model matrix. Then animated models using your shader skin on the GPU. A `.vert` that doesn't call it makes them fall back to the CPU ([Animation](animation.md#gpu-and-cpu-skinning)).

The engine also compiles every surface shader with `#define YETI_SURFACE 1` and the light limits (`MAX_DIRECTIONAL`, `MAX_POINT`, `MAX_SPOT`, `MAX_SHADOW_SPOT`, `MAX_SHADOW_POINT`, `MAX_CASCADES`). The [Lighting](xref:Yeti.Graphics.Lighting) API page lists every uniform and attribute by name. The built-in `lit.frag`, `lit.vert` and the two includes, in `src/Yeti.Client/Graphics/Shaders`, are the reference to copy from. Sandbox3D's `toon.frag`, `grass.vert` and `bob.vert` are worked examples.

Shaders hot-reload: save the file while the game runs and it recompiles. A shader that fails to compile fails to load, and the GLSL error is in the log. Surfaces whose shader isn't loaded draw with the default one.

## See also

- [Migrating your shaders](shader-migration.md): shader interface v2, with examples.
- [Choosing a backend](backends.md#shaders-on-sdl3): what SDL3 and native Vulkan ask of a shader.
- [Extending Yeti](extending-yeti.md#custom-rendering): your own renderables and render passes.
- API: [Shaders](xref:Yeti.Graphics.Shaders), [Material](xref:Yeti.Graphics.Material), [Lighting](xref:Yeti.Graphics.Lighting).
