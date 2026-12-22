# Migrating your shaders to shader interface v2

Yeti's own shaders moved to **shader interface v2** in M23. Your shaders can move too. This guide shows the changes,
with before and after examples for a surface shader, its own vertex shader and a screen shader. A test compiles every
example on this page and draws each pair, checking that both versions give the same pixels.

## The timeline

| Milestone | GLSL 330 custom shaders |
|---|---|
| M23 | Supported on every backend. |
| **M23b** | **Deprecated.** They still work on every backend. Loading one logs a warning once per file. On native Vulkan they draw through a compatibility layer; one it can't translate fails there (see "Not supported" below). |
| M24 or later | Removed, no earlier than M24. |

The warning names the file, the timeline and this page:

```text
'toon.frag?surface' is a GLSL 330 shader: deprecated since M23b and removed no earlier than M24. Port it to shader
interface v2 (#version 460, YETI_UNIFORM / YETI_TEXTURE declarations, yetiClip); see the shader migration guide
(docs/guides/shader-migration.md).
```

A shader is treated as GLSL 330 unless its `#version` line says 460. A surface shader warns if its `.frag` or its own
`.vert` is GLSL 330.

## What changes

The C# side doesn't change. `Shaders.Load`, `Shaders.LoadSurface`, `Material.Shader`, `MaterialUniforms`, `PostEffect`
and `RenderPass.SetUniform` work as before, with the same uniform names. The engine includes (`yeti_lighting.glsl`,
`yeti_vertex.glsl`, `yeti_platform.glsl`), the texture units and the vertex inputs also stay the same. Only the GLSL changes:

| GLSL 330 | Shader interface v2 |
|---|---|
| `#version 330` | `#version 460` |
| `uniform vec4 tint;` | `YETI_UNIFORM(vec4, tint)` |
| `uniform vec3 offsets[MAX_POINT];` | `YETI_UNIFORM_ARRAY(vec3, offsets, MAX_POINT)` (a number or a `#define`d name) |
| `uniform sampler2D noise;` | `YETI_TEXTURE(noise)` (a 2D texture on the same unit as before) |
| `gl_Position = matProjection * (matView * world);` | `gl_Position = yetiClip(matProjection * (matView * world));` |
| `gl_Position = yetiClipPosition(position, world.xyz);` | unchanged |

- **Declare what you read.** Declare every uniform with `YETI_UNIFORM` and every texture with `YETI_TEXTURE`. That
  includes the engine's own (`colDiffuse`, `time`, `viewPos`, the lights), unless an engine include you use declares it
  already. On native Vulkan a parameter is a member of the draw's record. On SDL3 and raylib it is a GLSL 330
  `uniform` again, so the shader compiles there exactly as before.
- **`yetiClip(clip)`** turns the clip position your vertex shader computes from the renderer's matrices into the
  backend's own conventions. On native Vulkan that is the 0..1 depth range of contract v2. On SDL3 and raylib it is the
  identity. `yetiClipPosition` from `yeti_vertex.glsl` already does it.
- **Depth you read back** goes through `yetiDepth(d)`, as before. On native Vulkan a perspective camera's projection
  (`matProjection`, `RenderPass.Projection`) has its far plane at infinity since M23b B5c, so unproject a depth with
  that matrix, or use `near / (1.0 - yetiDepth(d))`, rather than a formula with the camera's far distance; `yetiDepth(d)`
  is 1 on the sky ([Depth on the native backend](backends.md#shaders-on-native-vulkan)).
- **`discard`** in a v2 shader on native Vulkan ends the fragment, as SPIR-V 1.6 defines it. A GLSL 330 shader there
  demotes the fragment instead, which keeps it in its 2×2 quad as the older SPIR-V did. Derivatives after a `discard`
  (`texture` with mipmaps, `dFdx`) are only defined for the fragments that didn't discard, so compute them before you
  discard if a neighbour needs them.
- **Not supported:** sampler arrays, sampler types other than `sampler2D`, uniform blocks, and uniform types other
  than `float`, `int`, `bool`, the `vec` and `ivec` types, `mat3` and `mat4`. A shader that uses one of these still
  compiles on SDL3 and raylib. On native Vulkan it has no native form, and since M23b the native backend has no older
  path to draw it with: it fails to load like a shader with a compile error. The error names the shader, what has no
  native form and this guide, and the game keeps running: draws that use it are skipped (a surface shader's shadow
  variant falls back to the built-in depth shader). Port it as this page shows, or run that game on SDL3 or raylib.
  Initializers on uniforms (`uniform float x = 1.0;`) aren't read either: set the value from C#.

## A surface shader

Before: a banded "toon" surface shader in GLSL 330, lit by the engine's lights through `yeti_lighting.glsl`.

<!-- example: surface-before -->
```glsl
#version 330
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

uniform sampler2D texture0;
uniform vec4 colDiffuse;
uniform vec4 rimColor;  // material uniform: rgb color, a strength
uniform float bands;    // material uniform: light steps

out vec4 finalColor;

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    vec3 n = yetiFacingNormal(fragNormal);
    float steps = max(bands, 1.0);
    vec3 light = ceil(yetiLight(vec3(1.0), fragPosition, n) * steps) / steps;
    float rim = pow(1.0 - max(dot(n, normalize(viewPos - fragPosition)), 0.0), 3.0);
    finalColor = vec4(yetiFog(albedo.rgb * light + rimColor.rgb * rimColor.a * rim, fragPosition), albedo.a);
}
```

After: the same shader in shader interface v2. `viewPos` comes from `yeti_lighting.glsl`, as before.

<!-- example: surface-after -->
```glsl
#version 460
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

YETI_TEXTURE(texture0)
YETI_UNIFORM(vec4, colDiffuse)
YETI_UNIFORM(vec4, rimColor)  // material uniform: rgb color, a strength
YETI_UNIFORM(float, bands)    // material uniform: light steps

out vec4 finalColor;

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    vec3 n = yetiFacingNormal(fragNormal);
    float steps = max(bands, 1.0);
    vec3 light = ceil(yetiLight(vec3(1.0), fragPosition, n) * steps) / steps;
    float rim = pow(1.0 - max(dot(n, normalize(viewPos - fragPosition)), 0.0), 3.0);
    finalColor = vec4(yetiFog(albedo.rgb * light + rimColor.rgb * rimColor.a * rim, fragPosition), albedo.a);
}
```

## A surface shader's own vertex shader

Before: a `.vert` next to the `.frag`, swaying in the wind. The engine compiles it again with `SHADOW_PASS` defined for
the shadow maps, and with `YETI_SKINNING` for animated models.

<!-- example: vertex-before -->
```glsl
#version 330
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

uniform float time;
uniform float sway;     // material uniform: how far the tops move, in meters

out vec3 fragPosition;
out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vertexNormal;
    yetiDeform(position, normal);
    mat4 model = yetiModelMatrix();
    vec4 world = model * vec4(position, 1.0);
    world.x += sin(time * 1.7 + model[3].z) * sway * clamp(position.y + 0.5, 0.0, 1.0);
#ifndef SHADOW_PASS
    fragPosition = world.xyz;
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor * yetiInstanceColor();
    fragNormal = normalize(yetiNormalMatrix() * normal);
#endif
    gl_Position = matProjection * (matView * world);
}
```

After: the declarations become `YETI_UNIFORM`, and the clip position goes through `yetiClip`.

<!-- example: vertex-after -->
```glsl
#version 460
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

YETI_UNIFORM(float, time)
YETI_UNIFORM(float, sway)     // material uniform: how far the tops move, in meters

out vec3 fragPosition;
out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vertexNormal;
    yetiDeform(position, normal);
    mat4 model = yetiModelMatrix();
    vec4 world = model * vec4(position, 1.0);
    world.x += sin(time * 1.7 + model[3].z) * sway * clamp(position.y + 0.5, 0.0, 1.0);
#ifndef SHADOW_PASS
    fragPosition = world.xyz;
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor * yetiInstanceColor();
    fragNormal = normalize(yetiNormalMatrix() * normal);
#endif
    gl_Position = yetiClip(matProjection * (matView * world));
}
```

## A screen shader

Before: a post effect (`PostEffect`, or `RenderPass.BeginShader` for 2D draws) with a second texture and its own
parameters.

<!-- example: screen-before -->
```glsl
#version 330
#include "yeti_platform.glsl"

in vec2 fragTexCoord;
in vec4 fragColor;

uniform sampler2D texture0;   // the image so far
uniform sampler2D grain;      // a PostEffect texture uniform
uniform vec2 resolution;
uniform float time;
uniform float strength;       // a PostEffect uniform
uniform bool vignette;

out vec4 finalColor;

void main()
{
    vec4 color = texture(texture0, fragTexCoord) * fragColor;
    vec2 pixel = yetiFragCoord().xy;
    float noise = texture(grain, pixel / 64.0 + vec2(time * 0.37, time * 0.11)).r - 0.5;
    color.rgb += noise * strength;
    if (vignette) color.rgb *= 1.0 - 0.4 * dot(fragTexCoord - 0.5, fragTexCoord - 0.5) * resolution.x / resolution.y;
    finalColor = color;
}
```

After:

<!-- example: screen-after -->
```glsl
#version 460
#include "yeti_platform.glsl"

in vec2 fragTexCoord;
in vec4 fragColor;

YETI_TEXTURE(texture0)        // the image so far
YETI_TEXTURE(grain)           // a PostEffect texture uniform
YETI_UNIFORM(vec2, resolution)
YETI_UNIFORM(float, time)
YETI_UNIFORM(float, strength) // a PostEffect uniform
YETI_UNIFORM(bool, vignette)

out vec4 finalColor;

void main()
{
    vec4 color = texture(texture0, fragTexCoord) * fragColor;
    vec2 pixel = yetiFragCoord().xy;
    float noise = texture(grain, pixel / 64.0 + vec2(time * 0.37, time * 0.11)).r - 0.5;
    color.rgb += noise * strength;
    if (vignette) color.rgb *= 1.0 - 0.4 * dot(fragTexCoord - 0.5, fragTexCoord - 0.5) * resolution.x / resolution.y;
    finalColor = color;
}
```

## How each backend runs them

| | Native Vulkan | SDL3, raylib |
|---|---|---|
| Interface v2 | Compiled as GLSL 460 against the engine's own interface. Parameters are members of the draw's record, textures are slots of the bindless heap, and depth is the backend's own. | The same file as GLSL 330: `YETI_UNIFORM` and `YETI_TEXTURE` become `uniform` declarations and `yetiClip` is the identity. |
| GLSL 330 (deprecated) | Rewritten into the same form when it loads: the `uniform` declarations are removed and each name reads the draw's record, `discard` demotes, and an own vertex shader gets the depth conversion after its `main`. It draws the same pixels as before M23b. | Compiled exactly as before. |

Since M23b B5c, GLSL 330 shaders and v2 shaders both draw through contract v2 on the native backend, like the
engine's own shaders, and the older path is gone there (B5c part 2). A GLSL 330 shader the rewrite can't translate
(the "Not supported" list above) fails on native Vulkan with an error naming it and this page; the translator was not
extended for those cases, because each needs a new kind of heap slot or record member for a form this page asks you to
leave anyway. The device tests in `tests/Yeti.Backend.Sdl3.Tests` (`VulkanUserShaderDeviceTests`) draw GLSL 330
surface, shadow and screen shaders, and this page's examples, and check that the pixels and depth match the same
shaders drawn on SDL3's device (the older path), and that an untranslatable shader fails with that error.

## See also

- [Rendering and shadows](rendering-and-shadows.md#custom-surface-shaders): surface shaders, the includes and the
  texture units.
- [Choosing a backend](backends.md#shaders-on-native-vulkan): what the native backend does with shaders.
