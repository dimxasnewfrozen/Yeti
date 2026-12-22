# Build a small forest

**You'll have:** hills you shaped yourself, covered in conifers and grass that sway in the wind, with long shadows and a thin mist.

You need a 3D project. [The third-person character](third-person-character.md) is optional, but a forest is nicer to walk in. The Wildwood sample is this idea with scanned plants.

## 1. The ground

In YetiEditor:

1. Make a new scene (**File > New Scene...**, `forest.scene.json`) with a `Camera3D` and a `DirectionalLight` with `CastShadows` on, tilted down.
2. Choose **Terrain > Create Terrain...** in the menu, keep the defaults and click **Create**.
3. In the **Terrain** panel pick **Raise** and drag in the view. **Smooth** softens the result. Leave a flat clearing in the middle.
4. Under **Layers**, add a grass texture if you have one. Without layers, the ground is one flat colour.
5. Drag your player prefab into the clearing, and save.

With `Yeti.Physics3D` in the project, the terrain collides by itself.

## 2. The light

Select the camera and add two components:

- `Sky`: a gradient sky with a sun where your light comes from.
- `PostProcess`: turn on `TemporalAntiAliasing`, `AmbientOcclusion`, and `ToneMapping` with Mode `AgX`. Thin leaves and grass need the anti-aliasing.

Then open **Window > Lighting**, click **Create Scene Look**, and set:

| Field | Value | Why |
|---|---|---|
| `ShadowDistance` | 90 | Shadows far into the woods |
| `ShadowCascades` | 4 | Sharp near you, all the way out |
| `VolumetricFog` | `Density` 0.006, `HeightFalloff` 0.1 | The mist. Ticking it turns it on |
| `WindStrength` | 1.2 | How hard the trees sway |
| `FoliageBend` | 0.1 m | How far the grass leans |

Save the scene: the look belongs to this level.

## 3. Trees and grass

The plants aren't placed one by one. A `FoliageLayer` holds rules (how dense, how steep, what size), and Yeti places the plants around the camera, always in the same spots. The meshes here are made in code, so you can start without any art. Create `MyGame.Client/Forest.cs`:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Transforms;

namespace MyGame;

/// <summary>Grows trees and grass on every terrain. Add it in Program.cs.</summary>
public sealed class ForestPlugin : IPlugin
{
    public void Build(App app)
    {
        app.Resources.Get<TerrainRendering>().BaseColor = new Color(78, 88, 46); // the bare ground, until you paint layers
        app.AddSystem(Phase.Update, new PlantForestSystem(app.Resources.Get<Meshes>()));
    }
}

/// <summary>Gives each terrain that has none its foliage layers. They are rebuilt from these rules, never saved.</summary>
public sealed class PlantForestSystem(Meshes meshes) : QuerySystem<Terrain>
{
    private readonly List<Entity> _bare = [];

    protected override void OnUpdate()
    {
        _bare.Clear();
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (chunk.Entities[i].Children.Count == 0) _bare.Add(chunk.Entities[i]);
        foreach (var terrain in _bare) Plant(terrain); // after the loop: it creates entities
    }

    private void Plant(Entity terrain)
    {
        // A tree is two layers with the same seed and rules, so every crown stands on its trunk.
        var trees = new ScatterBrushSettings { Density = 0.02f, SlopeMax = 28f, ScaleMin = 0.8f, ScaleMax = 1.4f };
        var bark = new Material(new Color(92, 68, 48)) { Wind = new WindResponse(trunk: 0.12f) { Height = 7f } };
        var needles = new Material(new Color(46, 92, 44))
        {
            TwoSided = true, Translucency = 0.4f, TranslucencyColor = new Color(255, 236, 150),
            Wind = new WindResponse(trunk: 0.12f, branch: 0.06f, flutter: 0.02f) { Height = 7f },
        };
        Layer(terrain, trees, Prototype(meshes.Cylinder(0.18f, 4f, 8), bark, 150f, shadows: true), stiffness: 12f);
        Layer(terrain, trees, Prototype(Cones(), needles, 150f, shadows: true), stiffness: 12f);

        var meadow = new ScatterBrushSettings { Density = 14f, SlopeMax = 35f, ScaleMin = 0.7f, ScaleMax = 1.3f };
        var blades = new Material(new Color(98, 138, 56)) { TwoSided = true, Translucency = 0.6f };
        Layer(terrain, meadow, Prototype(Grass(), blades, 45f, shadows: false), stiffness: 1f);
    }

    private void Layer(Entity terrain, ScatterBrushSettings rules, ScatterPrototype prototype, float stiffness)
    {
        var layer = World.CreateEntity(new Transform3D(), new FoliageLayer(rules, new FoliagePrototype(prototype) { Stiffness = stiffness })
        {
            Seed = 7, Placement = FoliagePlacement.Auto, CastShadows = prototype.CastShadows,
        });
        terrain.AddChild(layer);
    }

    private static ScatterPrototype Prototype(Mesh mesh, Material material, float distance, bool shadows)
    {
        var prototype = ScatterPrototype.ForMesh(mesh, material);
        (prototype.DrawDistance, prototype.FadeDistance, prototype.CastShadows) = (distance, distance * 0.2f, shadows);
        return prototype;
    }

    /// <summary>A conifer's crown: three cones, from 1.2 m to 7 m.</summary>
    private Mesh Cones()
    {
        const int sides = 9;
        var (positions, indices) = (new List<Vector3>(), new List<int>());
        foreach (var (bottom, top, radius) in new[] { (1.2f, 4f, 1.7f), (2.8f, 5.6f, 1.3f), (4.4f, 7f, 0.9f) })
            for (var i = 0; i < sides; i++)
            {
                var (a, b) = (MathF.Tau * i / sides, MathF.Tau * (i + 1) / sides);
                indices.AddRange([positions.Count, positions.Count + 1, positions.Count + 2]);
                positions.Add(new Vector3(MathF.Cos(b) * radius, bottom, MathF.Sin(b) * radius));
                positions.Add(new Vector3(MathF.Cos(a) * radius, bottom, MathF.Sin(a) * radius));
                positions.Add(new Vector3(0, top, 0));
            }
        return meshes.Create([.. positions], [], [], [.. indices]);
    }

    /// <summary>Three thin blades leaning apart, with normals that point up so the meadow is lit evenly.</summary>
    private Mesh Grass()
    {
        var positions = new List<Vector3>();
        for (var i = 0; i < 3; i++)
        {
            var lean = new Vector3(MathF.Cos(i * 2.1f), 0, MathF.Sin(i * 2.1f));
            var side = new Vector3(-lean.Z, 0, lean.X) * 0.025f;
            positions.AddRange([lean * 0.05f - side, lean * 0.05f + side, lean * 0.2f + new Vector3(0, 0.4f, 0)]);
        }
        var normals = positions.ConvertAll(_ => Vector3.UnitY);
        return meshes.Create([.. positions], [.. normals], [], [0, 1, 2, 3, 4, 5, 6, 7, 8]);
    }
}
```

In `Program.cs`:

```csharp
.AddPlugin<ForestPlugin>()
```

To start in this level, set `GameInfo.StartupScene` in `MyGamePlugin.cs`, and `startupScene` in `yeti.project.json`, to `forest.scene.json`. Then **Build & Run**.

## 4. Make it yours

| To change | Edit |
|---|---|
| How many trees | `Density`: trees per square meter. 0.02 is one per 50 m² |
| Where they grow | `SlopeMax`, `HeightMin` and `HeightMax`, or `TerrainLayer` to follow a painted layer |
| A clearing | An entity with a `FoliageExclusion(radius)` |
| Better trees | `ScatterPrototype.ForModel` with a glTF tree, with [an impostor](../large-scenes.md#impostors) for the far ones |
| The bark, needles and grass, without a rebuild | [Material files](../rendering-and-shadows.md#material-files): `new Material(materials.Load("bark.material.json"))`, edited in the Inspector |
| Grass that bends around the player | `FoliageInteractor` on the player |
| The storm | `WindStrength` and `FoliageBend` in the Lighting panel, or `Wind.Strength` from code while playing |

## Common mistakes

- **You walk through the trees.** Foliage has no colliders. For trees that block, use a [scatter set](../large-scenes.md#scatter-sets) with `ScatterColliders`, painted with the scatter brush.
- **Crowns float beside their trunks.** Both layers need the same seed, rules and stiffness.
- **Nothing sways.** Wind on trees needs the native Vulkan backend. Elsewhere only the grass moves ([what runs where](../gpu-effects.md#what-runs-where)).
- **No forest in the editor.** It's client code, so it grows only in the game.

## Next

- [A day and night cycle](day-and-night.md), then [find out why a scene is slow](slow-scene.md).
- Reference: [Terrain](../terrain.md), [GPU foliage](../gpu-effects.md#gpu-foliage), [Foliage and wind](../foliage-and-wind.md), [Large scenes](../large-scenes.md) and [Sky and atmosphere](../sky-and-atmosphere.md).
