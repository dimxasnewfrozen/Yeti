# World streaming and scale

Big outdoor worlds don't fit in memory or in a frame budget all at once. This guide covers the three tools Yeti gives you for them:

- **Chunk streaming**: a grid of cells, each a scene, loaded and unloaded around the player.
- **Distance culling per layer**: small props stop drawing past a distance you choose.
- **Float precision**: how far from the origin a world can go, and why Yeti doesn't shift the origin for you.

Streaming lives in `Yeti.Core` (namespace `Yeti.Streaming`), so it is headless: a dedicated server streams the same way, or loads everything. Culling is in `Yeti.Client`.

## Chunk streaming

Split the world into square cells and make each one a scene (`.scene.json`), the same files you edit in the editor. A **`StreamingWorld`** lists the cells. The **`WorldStreamer`** resource loads the cells near any entity tagged **`StreamingSource`** and unloads the ones far from all of them. Loads run in the background through `SceneManager` additive loads ([Scenes and prefabs](scenes-and-prefabs.md#loading-scenes-in-code)), so a frame never waits for a file.

```csharp
using Yeti;
using Yeti.Assets;
using Yeti.Streaming;

var app = new App(new AppConfig { Name = "Forest" })
    .AddPlugin(new WorldStreamingPlugin());   // opt-in: adds the WorldStreamer resource and its system

app.OnStartup(a =>
{
    var data = a.Resources.Get<DataAssets>();
    var streamer = a.Resources.Get<WorldStreamer>();
    streamer.Use(data.Get(data.LoadNow<StreamingWorld>("world.streaming.data.json")));

    var player = a.World.CreateEntity(new Yeti.Transforms.Transform3D());
    player.AddTag<StreamingSource>();         // cells around the player load
});
```

The streaming system runs every frame in `First`, right after the scene manager has switched in what finished loading:

1. It measures each cell's distance to the nearest source, on the ground plane (height doesn't count), to the nearest point of the cell.
2. Cells farther than `UnloadDistance` from every source unload.
3. Cells within `LoadDistance` start loading: the highest priority first, then the nearest.

A frame with **no source at all** changes nothing: nothing loads or unloads until a source exists again. So destroying the player and creating a new one a frame later (a respawn), or removing the tag during a cutscene, keeps the world around it. To empty the world on purpose, call `streamer.Use(null)` or `Unload` the cells.

### The world file

A `StreamingWorld` is a data asset ([Scripts and data assets](scripts-and-data-assets.md)), so you can write it by hand, make it in the editor with **Create Data Asset...**, or build it in code. Name it `<name>.streaming.data.json` by convention.

```json
{
  "type": "yeti.streaming-world",
  "version": 1,
  "data": {
    "CellSize": 64,
    "Plane": "XZ",
    "LoadDistance": 96,
    "UnloadDistance": 128,
    "Chunks": [
      {"X": 0, "Y": 0, "Scene": "world/village.scene.json", "Priority": 10},
      {"X": 1, "Y": 0, "Scene": "world/forest-east.scene.json"}
    ],
    "Pattern": "world/cell_{x}_{y}.scene.json",
    "PatternMinX": -8, "PatternMinY": -8, "PatternMaxX": 7, "PatternMaxY": 7
  }
}
```

| Field | Default | What |
|---|---|---|
| `CellSize` | 64 | The side of a square cell, in world units. |
| `Plane` | `XZ` | `XZ` for 3D ground (cell Y runs along world Z), `XY` for a 2D world. |
| `Origin` | (0, 0) | Where cell (0, 0)'s minimum corner is. |
| `LoadDistance` | 96 | A cell starts loading when a source comes this close. |
| `UnloadDistance` | 128 | A cell unloads when every source is farther than this. |
| `Chunks` | none | Cells listed one by one: `X`, `Y`, `Scene`, `Priority` (default 0) and `PlaceAtCell`. |
| `Pattern` | none | A naming convention: `{x}` and `{y}` are replaced for every cell in the range `PatternMinX..PatternMaxX`, `PatternMinY..PatternMaxY`. Cells whose file doesn't exist are skipped, and a cell listed in `Chunks` wins. |

**Hysteresis.** Keep `UnloadDistance` above `LoadDistance`. The gap is what stops a cell from loading and unloading over and over while the player walks along its edge: a cell loads at 96 m and stays loaded until the player is 128 m away.

**Placing one scene in many cells.** `PlaceAtCell` (`PatternPlaceAtCell` for the pattern) moves the loaded scene's top-level entities by the cell's minimum corner, so one scene authored around (0, 0) can fill many cells. Without it, author each cell in world coordinates. The Sandbox3D sample's `--stream` flag fills a ring of cells with one tile scene this way.

### Budgets

Loading a cell spawns entities, and unloading deletes them; both cost frame time. The streamer's settings keep that bounded:

| Setting | Default | What |
|---|---|---|
| `MaxLoadsPerFrame` | 2 | The most loads started in one frame. |
| `MaxPendingLoads` | 4 | The most cells loading at once. |
| `MaxUnloadsPerFrame` | 4 | The most cells unloaded in one frame. |
| `MaxLoadedCells` | 64 | The most cells loaded or loading at once. When it's reached, a cell with a higher priority (or the same priority and nearer) evicts the worst loaded cell that is out of load range. |
| `RetryDelay` | 5 s | How long a cell whose load failed waits before it is tried again (real time). Going out of range and back also retries it. |
| `Enabled` | true | Off freezes streaming: nothing loads or unloads. |

### Events

`WorldStreamer.Events` lists what happened to cells this frame: `Loaded`, `Unloaded` and `Failed`, each with the cell, its `SceneInstance` and its scene path. Read it in any system that runs after `First`:

```csharp
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Streaming;

sealed class CellLogSystem(WorldStreamer streamer) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (ref readonly var e in streamer.Events)
            if (e.Kind == StreamingEventKind.Loaded) App.Log.LogInformation("cell {X},{Y} is in", e.Cell.X, e.Cell.Y);
    }
}
```

`GetState(x, y)`, `TryGetInstance(x, y, out instance)`, `LoadedCount`, `PendingCount` and `CellCount` answer questions about cells at any time. `CellAt(position)` on the world gives the cell a point is in.

### What a cell remembers

Nothing. When a cell unloads, its entities are deleted, so a chest opened or an enemy killed in it is forgotten. That is on purpose: what a cell should remember is your game's business. Two patterns work well:

- **Keep the state in your own data, keyed by cell.** Update it as things happen, apply it when the cell loads, and save it with `SaveGames` ([Scenes and prefabs](scenes-and-prefabs.md)). By the time `Unloaded` arrives, the cell's entities are already gone, so don't wait for it to read them.
- **Save before unloading yourself.** Read the cell's entities, save them, then call `streamer.Unload(x, y)`. The cell loads again when a source comes back in range.

```csharp
using System.Collections.Generic;
using Yeti;
using Yeti.Persistence;
using Yeti.Streaming;

/// <summary>Which chests the player opened, per cell. Saved with the rest of the game.</summary>
public sealed class OpenedChests
{
    public Dictionary<string, List<int>> ByCell { get; set; } = [];

    public static string Key(StreamingCell cell) => $"{cell.X},{cell.Y}";
}

sealed class RestoreChestsSystem(WorldStreamer streamer, OpenedChests opened) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (ref readonly var e in streamer.Events)
        {
            if (e.Kind != StreamingEventKind.Loaded || !opened.ByCell.TryGetValue(OpenedChests.Key(e.Cell), out var ids)) continue;
            // Find the cell's chests (SceneMember.Instance == e.Instance.Id) and open the ones in ids.
        }
    }
}

static class ChestSaves
{
    public static void Save(SaveGames saves, OpenedChests opened) => saves.Save("chests", opened);

    public static OpenedChests Load(SaveGames saves) => saves.TryLoad<OpenedChests>("chests", out var data) ? data : new();
}
```

A `Single` scene load replaces every additive scene, streamed cells included. The streamer reports those cells as `Unloaded` and loads them again if a source is still near.

### On a server

Streaming is headless, so the server runs it too, with every player tagged as a source: cells near any player stay loaded. A server that simulates the whole world sets `LoadAll`:

```csharp
using Yeti;
using Yeti.Streaming;

static class ServerStreaming
{
    public static void LoadEverything(App app) => app.Resources.Get<WorldStreamer>().LoadAll = true;
}
```

With `LoadAll`, every cell loads (still within the per-frame budgets) and none unloads, whatever the sources. The server skips client-only components in the cell scenes, such as meshes, as it does for any scene. `Sandbox3D.Server --stream` does this.

### What it isn't

It's a helper on top of linked scenes, not a world-partition system: it streams whole scenes per cell. It doesn't make levels of detail for distant cells, merge cells, split a [terrain](terrain.md) into cells, or move the world's origin. Pair it with per-layer culling (below), terrains' own level of detail, and the scatter renderer's LOD and distances ([Large scenes](large-scenes.md)) for what's drawn far away.

## Distance culling per layer

`Camera3D.LayerCullDistances` sets a maximum draw distance per render layer (`DrawOrder.Layer`, 0..31). A renderable whose bounding sphere lies entirely beyond its layer's distance isn't drawn by that camera, and doesn't cast shadows in its view either. Put small props on their own layer and stop drawing them at 50 m:

```csharp
using Yeti;
using Yeti.Graphics;

static class PropLayers
{
    public const int SmallProps = 3;

    public static Camera3D MainCamera()
    {
        var distances = new float[32];     // 0 means no limit
        distances[SmallProps] = 50f;
        return new Camera3D { Far = 2000f, LayerCullDistances = distances };
    }

    // Each prop: new DrawOrder { Layer = PropLayers.SmallProps } next to its MeshRenderer.
}
```

- It's per camera. A minimap camera can use other distances, or none.
- It applies to every 3D renderable, including your own `Renderable3D`s and `MeshInstances` sets (each set is culled as one sphere).
- [Terrain](terrain.md) chunks are culled one by one on the terrain's `RenderLayer`. A limit there leaves holes in the distance, so terrains usually go on a layer without one.
- [Scatter sets](large-scenes.md#scatter-sets) are culled per chunk and then per instance, on the `ScatterRenderer`'s `Layer`. A prototype's own `DrawDistance` applies on top: whichever is shorter wins.
- Null, a missing entry or 0 means no limit, and `Camera3D.Far` still clips everything.
- The array is shared between copies of the component, like `PostProcess.Effects`. Assign a new array to give a camera its own.

**Occlusion culling is out of scope.** Yeti has no occluders (GPU foliage and [meshlets](large-scenes.md#gpu-driven-meshlets-native-vulkan) test against the depth buffer, nothing else does): a mountain doesn't hide the forest behind it from the renderer. Frustum culling, per-layer distances, fog that ends before the far plane, and streaming far cells out are the tools for big open worlds.

## Float precision

Positions are 32-bit floats everywhere: transforms, physics, navigation, particles and the network. A float has 24 bits of precision, so the further from the origin, the coarser the steps between positions:

| Distance from the origin | Smallest step |
|---|---|
| 1 km | 0.06 mm |
| 4 km | 0.24 mm |
| 8 km | 0.5 mm |
| 16 km | 1 mm |
| 64 km | 4 mm |

**Guidance:**

- **Keep playable worlds within about 8 km of the origin** (a 16 km square). Physics contacts, character controllers and animation stay solid there.
- Between 8 and 20 km, expect visible jitter in fast first-person cameras, skinned characters seen up close, and physics stacks.
- Put the origin in the middle of the world, not at a corner: that halves the distance to the edges.
- Large distances inside one object are fine; it's the distance from the world's origin that counts.

### Why there's no origin-shift helper

An origin shift moves the whole world back towards (0, 0) when the player strays too far. It's cheap in a single-player game with one physics engine. In Yeti it would have to move, in the same frame and with the same offset:

- every transform, including interpolation snapshots (or everything would smear for a frame);
- every Bepu and Box2D body, their broad phases, and in-flight contacts and constraints;
- navmesh tiles baked in world coordinates, agents' paths and off-mesh links;
- particles already emitted in world space, decals, and trails;
- and, in multiplayer, the server's world and every client's, with replicated positions and prediction history agreeing on the offset tick by tick.

Doing that safely across all of them is a large, invasive change with many edge cases, and it doesn't fit "cheap and safe". Yeti leaves it out and recommends the 8 km budget above. A game that really needs more can split its world into separate scenes or levels (each with its own origin) and travel between them with a `Single` scene load.

## See also

- [Scenes and prefabs](scenes-and-prefabs.md): additive loads, `SceneManager`, linked scenes.
- [Terrain](terrain.md) and [Large scenes](large-scenes.md): the ground, and the LOD, impostors and scatter sets for what's far away.
- [Sky and atmosphere](sky-and-atmosphere.md): fog that hides the edge of the streamed area.
- [Multiplayer](multiplayer.md): server builds.
- API: [WorldStreamer](xref:Yeti.Streaming.WorldStreamer), [StreamingWorld](xref:Yeti.Streaming.StreamingWorld), [StreamingSource](xref:Yeti.Streaming.StreamingSource), [Camera3D](xref:Yeti.Graphics.Camera3D).
