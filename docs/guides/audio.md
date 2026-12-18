# Audio

The client plays sounds and music through the `AudioPlayer` resource. It has voices with a voice limit, a tree of buses, and music on two decks with crossfades. `AudioSource` components play positioned sounds. This guide covers what M18 adds on top: **ambience zones** (background beds and random one-shots), **reverb areas**, and **surface materials** for footsteps and impacts.

All of it is client-only, except surface materials. Those are headless, so servers and shared gameplay can use them too.

## Ambience zones

An `AmbienceZone` is a box or a sphere of background sound on an entity with a transform:

- a `Loop` (wind, a river, room tone) that fades in as the listener comes within `BlendDistance` meters and plays at full volume inside;
- up to four `Sprinkles`, one-shots (birds, creaks, drips) played every `SprinkleMinInterval`..`SprinkleMaxInterval` seconds, at a random volume, pitch and pan.

```csharp
world.CreateEntity(new Transform3D(), new AmbienceZone
{
    Size = new Vector3(400, 60, 400),
    BlendDistance = 20f,
    Loop = wind,
    Volume = 0.6f,
    Sprinkles = birds,
    SprinkleMinInterval = 2f,
    SprinkleMaxInterval = 7f,
    Seed = 1234,
});
world.CreateEntity(new Transform3D(new Vector3(50, 0, 80)), new AmbienceZone
{
    Shape = AudioZoneShape.Sphere,
    Radius = 12f,
    BlendDistance = 4f,
    Priority = 1,
    Sprinkles = AmbienceSounds.Of(drip),
});
```

- **Priorities.** Where zones overlap, a higher `Priority` covers a lower one. Inside the cave (priority 1) the forest goes quiet. At the cave's edge the forest keeps what the cave leaves: with the cave at weight 0.25, the forest plays at 0.75. Zones of the same priority add up.
- **Crossfades.** Gains move at `Ambience.CrossfadeTime` (1.5 s for a full fade), so walking through a door blends instead of jumping. `Ambience.GainOf(zone)` tells you where a zone is now.
- **Determinism.** Sprinkle timing and choices come from a generator seeded by `Seed`, or by the entity id when `Seed` is 0. The same seed gives the same sequence.
- **The listener.** It's the `AudioPlayer`'s: the entity tagged `AudioListener`, else the scene's default camera, else the 3D camera with the lowest order. Tag your main camera when a minimap camera shares its order.
- **Voices.** Loops and sprinkles are ordinary voices on the zone's `Bus` (Sfx by default). They count against `AudioPlayer.MaxVoices` and pause with the game on a pausing bus. A loop stops once its zone has faded out, below `Ambience.Threshold`.

## Reverb areas

A `ReverbZone` gives a space its sound: `RoomSize` (tail length), `Damping` (how dull the walls are), `Wet` (level) and `Width`. Zones blend by weight, like ambience. Over a zone's `BlendDistance`, the wet level fades out while the room keeps its character. Two full zones overlapping average their settings.

```csharp
world.CreateEntity(new Transform3D(new Vector3(50, 0, 80)), new ReverbZone
{
    Shape = AudioZoneShape.Sphere,
    Radius = 12f,
    BlendDistance = 4f,
    Settings = new ReverbSettings { RoomSize = 0.8f, Damping = 0.3f, Wet = 0.4f },
});
```

The `AudioReverb` resource has the global controls:

- `Enabled` turns zone reverb on or off.
- `MaxWet` caps the level (lower it while menus are up).
- `GlideTime` (0.5 s) is how long a change of space takes.
- `Override` forces settings, for an underwater or flashback effect.
- `Current` and `Active` report what the mix gets now.

**How it works, and its limit.** raylib's audio (miniaudio underneath) has no reverb, so Yeti runs its own. It's a small Freeverb-style reverb (eight comb and four allpass filters per channel) on raylib's mixed-audio processor hook. That hook sees the **final mix**. raylib's per-stream hook runs before volume and pan and can't tell which stream called. So there's no per-bus send: music and UI sounds inside a reverb zone are reverberated too. Keep wet levels modest, or use `MaxWet`. The processor is attached only while some zone is heard (or `Override` is set), and costs nothing otherwise. The audio device is shared by every App in the process, so several client Apps share one reverb: the hook is reference-counted and the settings applied last win.

## Surface materials

A `SurfaceMaterial` is a small number your game gives meaning to: grass, dirt, rock, wood, metal. Yeti defines none. 0 (`SurfaceMaterial.None`) means "not set". Put materials on:

- **colliders**, with a `ColliderSurface` component next to the collider: `entity.Add(new ColliderSurface(Wood))`;
- **terrain splat layers**, through `TerrainLayer.Surface` (saved in `.terrain` files since format version 2; older files load with none).

Then ask what's under a point. `PhysicsWorld3D.SurfaceAt(point)` casts a short ray down, against gravity's direction. For a terrain, it returns the most-weighted layer's material at the hit; for anything else, the collider's `ColliderSurface`. If you already have a hit, `SurfaceOf(hit)` answers for it. Without physics, `TerrainQueries.SurfaceAt` and `TerrainData.SurfaceAt` read terrains alone.

Which sound plays is game code. `SurfaceMap<T>` is an optional helper that maps materials to anything, with a fallback. This is the sandbox's footstep system (`samples/Sandbox3D.Client/CamFx.cs`):

```csharp
var steps = new SurfaceMap<Sound[]>(fallback: [stepGround]) { [Wood] = [stepWood] };

foreach (ref readonly var e in animators.Events)
{
    if (e.Name != "footstep" || !e.Entity.IsAlive || !e.Entity.Has<Hero>()) continue;
    var foot = e.Entity.Get<Transform3D>().Position;
    var set = steps[physics.SurfaceAt(foot, probe: 0.5f, mask: ~SandboxPlugin.CharacterCategory)];
    _rng = _rng * 1664525u + 1013904223u;
    if (set.Length > 0) audio.Play(set[(int)(_rng >> 16) % set.Length], volume: 0.5f);
}
```

The same lookup works for impact effects, tyre grip or AI path costs. On a server, `SurfaceMap<float>` might hold speed factors.

## Try it

- `samples/Sandbox3D.Client --ambience` generates a few sounds at startup.
- A forest bed with birds covers the ground, a quieter hut zone covers it inside, and a small-room reverb fills the hut. The zones' gains show above the help bar.
- Add `--cam-rig` to start the hero in the hut. Its floor is wood, so footsteps there sound different.

## See also

- [Physics](physics.md) for raycasts and `SphereCast`, and [Terrain](terrain.md) for splat layers.
- API: [AudioPlayer](xref:Yeti.Audio.AudioPlayer), [AmbienceZone](xref:Yeti.Audio.AmbienceZone), [Ambience](xref:Yeti.Audio.Ambience), [ReverbZone](xref:Yeti.Audio.ReverbZone), [AudioReverb](xref:Yeti.Audio.AudioReverb), [AudioZoneMath](xref:Yeti.Audio.AudioZoneMath), [SurfaceMaterial](xref:Yeti.Surfaces.SurfaceMaterial), [SurfaceMap](xref:Yeti.Surfaces.SurfaceMap`1).
