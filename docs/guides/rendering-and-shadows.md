# Rendering and shadows

This guide covers Yeti's 3D renderer: lights and the four kinds of shadow, cascades, the limits you can tune, instancing, custom surface shaders, render targets, post-processing and lit particles. [Your first 3D scene](first-3d-scene.md) is the gentler introduction; read it first if you haven't.

Everything here lives in `Yeti.Client`, so the code goes in your **client** project (a server never draws). The components still go in scene files: a server skips the ones it doesn't know.

The Sandbox3D sample (`samples/Sandbox3D.*`) uses every feature on this page. Its README lists the keys: F3 shows a field of 5,000 instanced blocks, F4 turns instancing off, F7 turns shadows off, F10 tints the shadow cascades, and G spawns a crowd of animated robots.

## Lights

A light is an entity with a `Transform3D` and one of these components:

| Component | Fields | Shines |
|---|---|---|
| `DirectionalLight` | `Color`, `Intensity`, `CastShadows` | Everywhere, down the entity's local -Z. Position doesn't matter. |
| `PointLight` | `Color`, `Intensity`, `Range`, `CastShadows` | In every direction, fading to zero at `Range` meters. |
| `SpotLight` | `Color`, `Intensity`, `Range`, `InnerAngle`, `OuterAngle`, `CastShadows` | A cone down local -Z. Full brightness inside `InnerAngle`, nothing past `OuterAngle` (half-angles in degrees, up to 89). |

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

app.OnStartup(a =>
{
    // A sun, tilted down, that casts shadows.
    a.World.CreateEntity(
        new Transform3D(Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.6f, -0.9f, 0)),
        new DirectionalLight(Color.White, 1f, castShadows: true));

    // A warm lamp with shadows in every direction, and a spot light aimed down.
    a.World.CreateEntity(new Transform3D(new Vector3(-3, 3, 2)),
        new PointLight(new Color(255, 170, 90), 1.2f, range: 12f, castShadows: true));
    a.World.CreateEntity(
        new Transform3D(new Vector3(4, 5, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2)),
        new SpotLight(Color.White, 2f, range: 15f, innerAngle: 15f, outerAngle: 25f, castShadows: true));
});
```

**How many lights count.** Each camera uses up to 4 directional, 8 point and 4 spot lights by default. When there are more, it picks the visible ones, preferring bright and near lights. The limits are settings on the `Lighting` resource:

| Setting | Default | Range |
|---|---|---|
| `MaxDirectionalLights` | 4 | 1..16 |
| `MaxPointLights` | 8 | 0..64 |
| `MaxSpotLights` | 4 | 0..64 |
| `MaxShadowedSpotLights` | 2 | 0..16 |
| `MaxShadowedPointLights` | 1 | 0..8 |

The limits are compiled into the shaders, so set them **while building the app**, before it starts. Setting one later throws. **Window > Lighting** in the editor shows them, how much of the uniform budget they use, the ambient light and the default light.

Ambient light and fog are on `Lighting` too (`Ambient`, `Fog`), and a scene can override them through its `SceneSettings` ([Scenes and prefabs](scenes-and-prefabs.md#scene-settings)). `Lighting.GroundAmbient` makes the ambient light hemispheric: `Ambient` from above, `GroundAmbient` from below. A `Sky` can set both, and a time of day drives them ([Sky and atmosphere](sky-and-atmosphere.md)). With no light entities at all, `Lighting.UseDefaultLight` lights the scene from `DefaultLightDirection`, so meshes are never black by accident.

## Shadows

Every light type can cast shadows. Tick `CastShadows` on the light, and that's it. There are four kinds:

| Kind | Made by | How it works |
|---|---|---|
| **Directional, one map** | a `DirectionalLight`, `Shadows.Cascades = 1` (the default) | One shadow map fitted to the camera's view, out to `Shadows.Distance`. Good up to about 40 m. |
| **Directional, cascaded** | the same light, `Shadows.Cascades` 2..4 | Several maps, each covering a slice of the view: sharp near the camera, coarser far away. For long shadow distances. |
| **Spot** | a `SpotLight` | One perspective map covering the cone, out to its `Range`. |
| **Point** | a `PointLight` | Six maps, one per cube face, out to its `Range`. The most expensive shadow there is. |

Only **one** directional light casts: the first one found with `CastShadows` set. Of the spot and point lights lighting a camera, the best `MaxShadowedSpotLights` (2) and `MaxShadowedPointLights` (1) with `CastShadows` cast; the others still light, without shadows.

**What casts and receives.** `MeshRenderer` and `ModelRenderer` have `CastShadows` and `ReceiveShadows`, both on by default. Transparent objects (albedo alpha below 255) don't cast. Particles neither cast nor receive.

**Which cameras.** `Camera3D.Shadows` is `Auto` by default: window cameras draw shadows, and cameras that draw into a render target (a minimap, a mirror) skip them, because every shadowed camera renders its own shadow maps. Set it to `On` to give a render-target camera shadows, or `Off` to turn them off for any camera.

### Shadow settings

`Lighting.Shadows` is a `ShadowSettings` struct. Change a copy and assign it back:

```csharp
var lighting = app.Resources.Get<Lighting>();
var shadows = lighting.Shadows;
shadows.Distance = 80f;        // meters from the camera
shadows.Cascades = 4;          // 4 cascades...
shadows.Resolution = 1024;     // ...of 1024 px each: the memory of one 2048 map
lighting.Shadows = shadows;
```

| Field | Default | What |
|---|---|---|
| `Enabled` | true | Master switch. |
| `Distance` | 40 | How far shadows reach, in meters. Shorter is sharper. They fade out over the last 10%. |
| `Resolution` | 2048 | Size of each directional cascade's map, 256..8192. |
| `Strength` | 1 | 0 is invisible, 1 removes all of the light. |
| `DepthBias`, `NormalBias` | 1, 1.5 | Offsets, in texels, against "shadow acne". Too high and shadows detach from their casters. |
| `Softness` | 1 | Filter radius: 0 hard, 1 a 3×3 kernel, 2 a 5×5 kernel. |
| `Cascades` | 1 | Directional cascades, 1..4. |
| `CascadeSplitLambda` | 0.75 | How the cascade splits are spread: 0 evenly, 1 logarithmically (more detail up close). |
| `CascadeBlend` | 0.1 | The fraction of each cascade that blends into the next, so the change in sharpness doesn't show as a line. |
| `DebugCascades` | false | Tints the cascades red, green, blue and yellow. |
| `LocalResolution` | 512 | Size of each spot-light map and each point-light cube face, 128..4096. |
| `LocalNear` | 0.1 | The near plane of spot and point shadow cameras, in meters. |

A scene's `SceneSettings` can override `Distance` and `Strength` while it's loaded.

### Cascades and the debug view

One map is the right choice at the default 40 m: every extra cascade draws the shadow casters again. Use 3 or 4 cascades when shadows must reach far (open landscapes, a high camera), and lower `Resolution` to keep the memory the same.

To see where the splits fall, set `DebugCascades`, or tick **Tint cascades** in **Window > Lighting**. Each cascade's area is tinted a different colour. If the nearest cascade (red) covers too little, lower `CascadeSplitLambda`; if close shadows are blurry, raise it.

### Budgets and limits

Shadows cost GPU time and a few fixed resources. The numbers, so you can plan:

- **Depth passes.** Each cascade, each shadowed spot light and each point-light face is one pass over the casters it can see. A shadowed point light is six passes. `RenderStats.ShadowPasses` counts them, and the F1 overlay shows them as "shadow tiles".
- **Atlases.** The directional cascades share one atlas (texture unit 14). All spot and point shadows share a second atlas (unit 15) of `LocalResolution` tiles: `MaxShadowedSpotLights + 6 × MaxShadowedPointLights` of them. An atlas that would pass 8192 pixels a side shrinks its tiles, and the renderer clamps to what the GPU supports.
- **Uniform slots.** OpenGL 3.3 guarantees 256 `vec4` uniform slots per shader. The light arrays may take 160 (`Lighting.LightUniformBudget`): 2 per directional light, 3 per point, 5 per spot, 5 more per shadowed spot and 1 more per shadowed point light. The cascades take a fixed 25 on top. The defaults take 63. Raising a limit past the budget throws, so lower another one first.
- **Texture units.** OpenGL 3.3 guarantees 16, and they are the contract on every backend (see [the table below](#texture-units)): 0 is the material's texture, 1..4 the `MaterialUniforms` textures, **13** the GPU skinning bone texture, **14** the directional shadow atlas, **15** the spot/point shadow atlas. Units **5..12** are free for your own renderables.

## Instancing

When many `MeshRenderer`s share a mesh and an equal material, Yeti draws them with **one instanced draw call** per batch, in the lit pass and every shadow pass. You don't do anything to get it.

**What batches:** opaque renderers with the same mesh, shader, texture, emissive, unlit, shadow receiving and `MaterialUniforms`. Their `Albedo` may differ: it becomes a per-instance tint. Each renderer is still frustum culled on its own. **Transparent renderers are never batched**, because they must draw back to front.

The `Instancing` resource has the settings:

| Setting | Default | What |
|---|---|---|
| `Enabled` | true | Off draws every renderer with its own call. |
| `MinBatchSize` | 2 | The fewest renderers that make an instanced draw. |
| `MaxInstancesPerDraw` | 16,384 | Bigger batches are split. |

**Explicit instancing.** For thousands of things that don't need to be entities (grass, debris, rocks), keep them in a `MeshInstances` set. It's one renderable with one bounding sphere, drawn instanced in the lit and shadow passes:

```csharp
app.OnStartup(a =>
{
    var rocks = new MeshInstances(a.Resources.Get<Meshes>().Sphere(0.3f), new Material(new Color(120, 110, 100)), capacity: 2000);
    var random = new Random(42);
    for (var i = 0; i < 2000; i++)
    {
        var position = new Vector3(random.NextSingle() * 40 - 20, 0.1f, random.NextSingle() * 40 - 20);
        rocks.Add(Matrix4x4.CreateTranslation(position));
    }
    a.Resources.Get<RenderPipeline>().Add(rocks);
});
```

`Add`, `Set`, `RemoveAt` and `Clear` change the set; `Worlds` and `Tints` are spans you can write directly (call `MarkChanged()` after moving instances through `Worlds`). The whole set is culled as one sphere, so split a huge field into a few sets by area. From your own `Renderable3D`, `pass.MeshInstanced(mesh, material, worlds, tints)` does the same in one call.

**Measuring.** The `RenderStats` resource counts the last frame's work: `MeshDraws`, `InstancedDraws`, `Instances`, `ShadowPasses` and `DrawCalls`. The F1 stats overlay shows the same numbers. In Sandbox3D, the 5,000-block field takes 2.9 ms a frame with instancing and 33 ms without.

## Custom surface shaders

A **surface shader** replaces the lighting for one material (`Material.Shader`), one model (`ModelRenderer.Shader`), or everything (`Lighting.Shader`). Load it with `Shaders.LoadSurface`:

```csharp
var material = new Material(new Color(90, 170, 255));
material.Shader = a.Resources.Get<Shaders>().LoadSurface("wavy.frag");  // uses wavy.vert too, if it exists
material.Uniforms.Set("height", 0.2f);                                  // your own uniforms: up to 4
```

It's a GLSL 330 fragment shader, with an optional vertex shader of the same name ending in `.vert`. The engine fills in the camera, lights, shadows and fog. Rather than declaring all of those, **include the engine's helpers** right after the `#version` line:

- **`yeti_lighting.glsl`** (for the `.frag`) declares every light, shadow and fog uniform, and gives you `yetiLight(albedo, position, normal)` (ambient plus every light, with shadows), `yetiFog(color, position)` and `yetiFacingNormal(normal)`.
- **`yeti_vertex.glsl`** (for the `.vert`) declares the matrices and the instancing attributes, and gives you `yetiDeform`, `yetiModelMatrix()`, `yetiNormalMatrix()`, `yetiInstanceColor()` and `yetiClipPosition(position, world)`.
- **`yeti_platform.glsl`** (any shader; `yeti_lighting.glsl` already includes it) holds the coordinate conventions of the GPU backend: `yetiFragCoord()` (the fragment's window position with the origin at the lower left, like GL's `gl_FragCoord`), `yetiFrontFacing()` (`gl_FrontFacing`, corrected for off-screen passes, where Y is flipped), `yetiNdcToUv(ndc)` and the `flipFacing` uniform. The helpers are the portable spelling, but raw `gl_FragCoord` and `gl_FrontFacing` work too: the SDL3 (Vulkan) backend keeps OpenGL's conventions, so both mean the same on every backend. SDL3 has a few rules of its own (each stage reads at most 4 KB of uniforms, sampler arrays take constant indices): see [Choosing a backend](backends.md#shaders-on-sdl3).

### Texture units

A sampler reads the unit the engine binds for its name, the same on every backend (the engine sets each sampler's unit once, when the shader links):

| Unit | Sampler | What |
|---:|---|---|
| 0 | `texture0` | the material's texture (`Material.Texture`; white when none) |
| 1..4 | your own `sampler2D`s | `MaterialUniforms` textures, in the order your shader declares them |
| 5..12 | | free for your own renderables (the sky borrows 5..10 while it draws, before the scene; decals bind 0..2 for their own draws) |
| 13 | `yetiBones` | the GPU skinning bone texture (`yeti_vertex.glsl`) |
| 14 | `shadowMap` | the directional shadow atlas (`yeti_lighting.glsl`) |
| 15 | `localShadowMap` | the spot and point shadow atlas (`yeti_lighting.glsl`) |

Vertex inputs have fixed locations too: `vertexPosition` 0, `vertexTexCoord` 1, `vertexNormal` 2, `vertexColor` 3, `vertexTangent` 4, `vertexTexCoord2` 5, `vertexBoneIndices` 6, `vertexBoneWeights` 7, `instanceTransform` 10..13, `instanceColor` 14, `instanceBoneOffset` 15.

A complete pair, `wavy.frag` and `wavy.vert`, that ripples a surface and still gets the engine's lighting, shadows, fog, instancing and skinning:

```glsl
#version 330
// wavy.vert
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

uniform float time;
uniform float height;   // a material uniform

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
    gl_Position = matProjection * (matView * world);
}
```

```glsl
#version 330
// wavy.frag
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

uniform sampler2D texture0;
uniform vec4 colDiffuse;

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

## 3D debug drawing and layers

The `Draw` resource has 3D debug commands: `Line3D`, `Box`, `BoxWire`, `Sphere`, `SphereWire`, `Grid` and `Ray`. Each takes an optional `layer` (0..31, default 0), tested against each camera's `Camera3D.LayerMask` like a renderable's `DrawOrder.Layer`. So a gizmo drawn on layer 5 shows in the main view and not in a minimap camera whose mask leaves out bit 5. A layer outside 0..31 throws. Renderables' layers also carry per-camera draw distances, `Camera3D.LayerCullDistances` ([World streaming and scale](world-streaming.md#distance-culling-per-layer)).

```csharp
draw.Line3D(Vector3.Zero, new Vector3(0, 5, 0), Color.Red, layer: 5);
```

## Render targets

A **render target** is an image a camera draws into instead of the window: a minimap, a mirror, a security monitor. Show it anywhere a texture goes: a `Sprite`, a `Material.Texture`, a `UiImage`, or `Draw.Texture`.

There are two ways to get one:

- **As an asset**, which scenes can save. A `.rendertarget.data.json` file holds the size and filter:

  ```json
  {
    "type": "yeti.render-target",
    "version": 1,
    "data": { "Width": 220, "Height": 220, "Filter": "Bilinear" }
  }
  ```

  In the editor, drop the file on a camera's `Target` field and on a screen's material texture, and save: both save as the file's path, and loading the scene creates the target. In code, `RenderTargets.Load("minimap.rendertarget.data.json")`. Editing the file hot-reloads the target at its new size. In the editor, **Create Data Asset...** makes one: pick `RenderTargetSettings` and name the file so it ends in `.rendertarget.data.json`.

- **In code**, with `RenderTargets.Create(width, height)`. These have no file, so they save as none.

```csharp
app.OnStartup(a =>
{
    var minimap = a.Resources.Get<RenderTargets>().Load("minimap.rendertarget.data.json");
    a.World.CreateEntity(
        new Transform3D(new Vector3(0, 40, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2)),
        new Camera3D { Target = minimap, Projection = ProjectionMode.Orthographic, OrthoSize = 30 });
});
```

Cameras with a target render before window cameras. Remember that they skip shadows unless `Camera3D.Shadows` is `On`. Render targets need the window, so load or create them in `app.OnStartup` or in a system, not while building the app.

## Post-processing

Add a `PostProcess` component to a camera entity (2D or 3D). The camera then renders into an HDR buffer, and these run as full-screen passes:

- `Bloom`: glow around bright pixels (`Threshold`, `Intensity`, `Radius`, `SoftKnee`).
- `ToneMapping`: `None`, `Reinhard` or `Aces`, with an `Exposure`.
- `ColorGrading`: contrast, saturation, brightness, tint and vignette.
- `Ssao`: screen-space ambient occlusion for 3D cameras ([Sky and atmosphere](sky-and-atmosphere.md#ambient-occlusion-ssao)).
- `Effects`: your own screen shaders, in order, after the built-in ones.

Each part has an `Enabled` flag, and with nothing enabled it costs nothing. Everything, effects included, is saved in scenes and edited in the Inspector.

A **screen shader** is a GLSL 330 fragment shader that reads the image so far (`texture0`) and writes `finalColor`. It may declare `uniform vec2 resolution` and `uniform float time`, and `#include "yeti_platform.glsl"` for `yetiFragCoord()` (the pixel position, lower-left origin, on every backend). Load it with `Shaders.Load` (not `LoadSurface`), wrap it in a `PostEffect` and give it up to 4 uniforms:

```csharp
app.OnStartup(a =>
{
    var shaders = a.Resources.Get<Shaders>();
    var scanlines = new PostEffect(shaders.Load("scanlines.frag"));   // the constructor enables it
    scanlines.Set("strength", 0.35f);

    a.World.CreateEntity(new Transform3D(new Vector3(0, 3, 8)), new Camera3D(), new PostProcess
    {
        Bloom = new Bloom { Enabled = true },
        ToneMapping = new ToneMapping { Mode = ToneMapper.Aces },
        Effects = [scanlines],
    });
});
```

### `PostEffect` is a struct: mind the copies

`PostEffect` is plain data, which is what lets scenes save it. But it means copies are separate values, while the `Effects` *array* is shared:

```csharp
ref var post = ref camera.Get<PostProcess>();

post.Effects![0].Set("strength", 0.5f);   // right: changes the element in the array
ref var effect = ref post.Effects[0];     // right: a reference to the element
effect.Enabled = false;

var copy = post.Effects[0];               // a copy: changing it changes nothing on screen
foreach (var e in post.Effects) { }       // each e is a copy too

var snapshot = camera.Get<PostProcess>(); // a copy of the component, but its Effects is the SAME array:
snapshot.Effects = (PostEffect[])snapshot.Effects!.Clone();  // clone it before changing the copy
```

`default(PostEffect)`, and the elements of a new array, are **disabled**. The constructor enables the effect, and so does the editor when you add one in the Inspector.

## Lit and fogged particles

3D particles are unlit by default: fire, sparks and magic keep their own colours. Smoke, dust and snow look better lit. Set `ParticleEmitter.Lighting`:

```csharp
new ParticleEmitter
{
    Tint = new Color(150, 120, 90),
    Lighting = ParticleLighting.Lit | ParticleLighting.Fog,
}
```

- `Lit`: each particle is lit once at its centre by the ambient light, the directional lights and the strongest point and spot lights reaching the emitter (`Particles.MaxLightsPerEmitter`, 4 by default).
- `Fog`: particles fade into the fog with distance, like surfaces.

The lighting is computed on the CPU and baked into the particle colour. So lit particles have no shadows, are clamped to full brightness, and don't trigger bloom. 2D particles ignore the setting.

## Mesh particles

Set `ParticleEmitter.Mesh` and each particle becomes a copy of that mesh: rock debris, leaves, shell casings.

```csharp
var debris = new ParticleEmitter
{
    Rate = 0,
    Loop = false,
    Bursts = ParticleBursts.One(new ParticleBurst(0f, 24)),
    Shape = ParticleShape.Sphere,
    Radius = 0.3f,
    Speed = new ParticleRange(3f, 7f),
    Gravity = new Vector3(0, -9.8f, 0),
    Size = new ParticleRange(0.08f, 0.2f),
    AngularVelocity = new ParticleRange(-360f, 360f),
    Mesh = rock,
    MeshMaterial = stone,
    MeshCastShadows = true,
};
```

- **Scale and spin.** Each particle is the mesh scaled by its size and spun by `Rotation` and `AngularVelocity` around its own random axis.
- **Colour.** It's tinted by `MeshMaterial.Albedo` × `Tint` × `ColorOverLifetime`.
- **Lighting.** It's lit by the lit shader like any surface, and receives shadows. It casts them if you set `MeshCastShadows` (off by default, because many small casters cost shadow-map time).
- **Drawing.** Each emitter is one instanced draw call ([Instancing](#instancing)). An opaque material draws in the opaque pass; an albedo alpha below 255 puts the particles in the transparent pass, faded by `AlphaOverLifetime`.
- **Ignored settings.** The billboard settings (`Texture`, `Look`, `Blend`, `Lighting`, sprite sheets) don't apply.

## Trails

A `Trail` draws a ribbon behind a moving point: a sword swing, a projectile streak, a magic wisp. It samples the point as it moves, keeps each sample for `Lifetime` seconds (0.4 by default), and adds a new one once the point has moved `MinVertexDistance` (0.05 m). The newest end is always drawn at the current position, so the ribbon never lags behind.

```csharp
world.CreateEntity(new Transform3D(), new Trail
{
    Width = 0.15f,
    Lifetime = 0.3f,
    WidthOverLength = ParticleCurve.Linear(1f, 0f),
    Texture = default,
    TextureMode = TrailTextureMode.Tile,
    TileLength = 0.5f,
});
```

- **What it follows.** By default, its own entity. Set `Source` to follow another entity, and `Bone` to follow a bone of that entity's `Animator`. Bones are sampled after animation and IK, where they're drawn. `Offset` is the point in that space.
- **Sword trails.** `Alignment = TrailAlignment.Local` spans the ribbon from the point to `Offset + Edge`, so it sweeps a blade's surface. `Trail.Blade` sets that up:

```csharp
world.CreateEntity(Trail.Blade(hero, "Hand.R", hilt: new Vector3(0, 0.1f, 0), blade: new Vector3(0, 0.9f, 0)) with
{
    ColorOverLength = ColorGradient.Linear(new Color(200, 230, 255, 220), new Color(80, 140, 255, 0)),
});
```

  The offsets are in the bone's own space, which carries the model's import scale.
- **Looks.** `Width` × `WidthOverLength` and `Tint` × `ColorOverLength` run from the head (0) to the tail (1), by each point's age, so the tail thins and fades as it dies. The texture's u runs along the trail (`Stretch` once, or `Tile` every `TileLength` meters) and v across it.
- **Blending and lighting.** `Blend` is `Additive` by default (glows; on a bright background prefer `Alpha`). `Lighting` takes the particles' `Lit` and `Fog` flags, with the same CPU shading and no shadows.
- **Control.** `Emitting = false` lets the trail die out (a sword between swings). `Trails.Clear(entity)` empties it at once (a teleport).
- **Memory.** Point buffers are pooled per entity and reused when a trail goes away. Sampling and drawing allocate nothing once a buffer has reached `MaxPoints` (64).

## Camera occluder fade

Objects with a `CameraOccluder` dither out when they come between a camera rig and its target, or are cut away while the target is inside an `OccluderVolume`. [Cameras](cameras.md#occluders-fade-and-cutaway) covers the setup. The renderer side:

- The built-in lit shader has a `uniform float occluderFade` (the fraction of pixels dropped, 0 for none) and discards with a dither (interleaved gradient noise, sampled apart from the LOD crossfade's so the two don't line up). There's no transparency pass and no sorting, and depth stays correct.
- Instanced mesh renderers: a faded renderer carries its fade in its batch key, so it draws in its own batch with the uniform set. The others keep batching.
- LOD renderers: the fade folds into the per-instance crossfade code, so they keep their single instanced draw.
- Model renderers (not skinned) set the uniform per mesh. Fades show only in the cameras whose focus caused them (see [Cameras](cameras.md#occluders-fade-and-cutaway)). Scatter instances fade with `ScatterPrototype.FadeAsOccluder`, through the crossfade code. Skinned models, terrains and custom surface shaders that don't declare `occluderFade` draw unfaded.
- Shadow passes ignore the fade (unless `CastShadowsWhenHidden` is off and the object is fully hidden).

## What's not there yet

- No lightmaps, global illumination, reflection probes or screen-space reflections. SSAO is there ([Sky and atmosphere](sky-and-atmosphere.md#ambient-occlusion-ssao)).
- No occlusion culling: frustum culling and per-layer draw distances only ([World streaming and scale](world-streaming.md#distance-culling-per-layer)).
- Terrains have their own level of detail ([Terrain](terrain.md)). Mesh LOD, impostors, alpha cutout and scatter sets are in [Large scenes](large-scenes.md).
- No shader graph: surface shaders are GLSL.
- Only one directional light casts shadows. Shadows are filtered with PCF; there are no contact or soft area shadows.
- Billboard particles and trails don't cast or receive shadows, and lit ones can't bloom. Mesh particles are lit and can cast shadows.
- The renderer draws through Yeti's GPU device layer; today's only GPU backend is OpenGL 3.3 (on raylib's window and context). A Vulkan backend (SDL3 GPU) is the next milestone; Direct3D and Metal aren't planned yet. See [Extending Yeti](extending-yeti.md#backends).

## See also

- [Your first 3D scene](first-3d-scene.md), [Animation](animation.md) and [Cameras](cameras.md).
- [Extending Yeti](extending-yeti.md#custom-rendering): your own renderables and render passes.
- API: [Lighting](xref:Yeti.Graphics.Lighting), [ShadowSettings](xref:Yeti.Graphics.ShadowSettings), [Instancing](xref:Yeti.Graphics.Instancing), [MeshInstances](xref:Yeti.Graphics.MeshInstances), [RenderStats](xref:Yeti.Graphics.RenderStats), [Shaders](xref:Yeti.Graphics.Shaders), [RenderTargets](xref:Yeti.Graphics.RenderTargets), [PostEffect](xref:Yeti.Graphics.PostEffect).
