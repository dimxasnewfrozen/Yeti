# Particles and trails

This guide covers the looks of 3D particles (lighting, fog, meshes) and trails. Particles come from a `ParticleEmitter` component on an entity with a transform; every field is editable in the Inspector. Everything here is client code.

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

On native Vulkan and SDL3 an emitter can also be **simulated on the GPU** (`ParticleEmitter.Simulation`), for hundreds of thousands of particles with turbulence and depth-buffer collisions; lit GPU particles take the lights of their light cluster. See [GPU particles and foliage](gpu-effects.md#gpu-particles).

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
- **Drawing.** Each emitter is one instanced draw call ([Instancing](rendering-and-shadows.md#instancing)). An opaque material draws in the opaque pass; an albedo alpha below 255 puts the particles in the transparent pass, faded by `AlphaOverLifetime`.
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

## See also

- [GPU particles](gpu-effects.md#gpu-particles): turbulence, depth collisions and very large counts.
- [Combat and interaction](combat-and-interaction.md): hit effects and weapon trails in use.
- API: [ParticleEmitter](xref:Yeti.Graphics.ParticleEmitter), [Trail](xref:Yeti.Graphics.Trail).
