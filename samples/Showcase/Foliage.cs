using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Transforms;

namespace Showcase;

/// <summary>The foliage layers the panel switches.</summary>
internal sealed class FoliageState
{
    public readonly List<Entity> Layers = [];
}

/// <summary>
/// The valley's foliage (M22 S7): dense grass where the terrain is grassy and conifers on the slopes, both foliage
/// layers on the valley terrain, placed on the GPU where it can (SDL3) and on the CPU otherwise. A tree is two layers with
/// the same seed and rules (a trunk layer and a crown layer: the same rules place them in the same spots), so each part
/// keeps its own material. Exclusions keep the grass out of the huts and the campfire, and the trees clear of the village
/// and the plinth; the walking camera bends the grass (FlyCamera adds its FoliageInteractor).
/// </summary>
internal static class Foliage
{
    /// <summary>Grass clumps per square meter, the grass ring (m) and the tree density (per m²).</summary>
    public const float GrassDensity = 36f, GrassDistance = 55f, TreeDensity = 0.005f;

    public static void Add(App app, Entity valley, Meshes meshes, Func<float, float, float> ground)
    {
        var state = app.Resources.Insert(new FoliageState());
        var settings = app.Resources.Get<FoliageSettings>();
        settings.MaxGpuInstances = 1_048_576; // room for the grass ring at the showcase's density (the quality tier caps it)

        // Grass: a clump of three blades, two-sided, swaying freely; the low sun shines through the blades (M24).
        var blades = Grass(meshes);
        var grassMaterial = new Material(new Color(98, 138, 56))
        {
            TwoSided = true, Roughness = 0.9f, Translucency = 0.6f, TranslucencyColor = new Color(255, 236, 150), Thickness = 0.2f,
        };
        var grass = ScatterPrototype.ForMesh(blades, grassMaterial, "grass");
        grass.DrawDistance = GrassDistance;
        grass.FadeDistance = 12f;
        grass.CastShadows = false;
        var grassRules = new ScatterBrushSettings { Density = GrassDensity, SlopeMax = 32f, ScaleMin = 0.7f, ScaleMax = 1.3f, AlignToNormal = 0.5f };
        state.Layers.Add(Layer(app, valley, "Grass", new FoliageLayer(grassRules, new FoliagePrototype(grass) { Stiffness = 1f, BladeWidth = 0.05f, RootOcclusion = 0.5f })
        {
            Seed = 11, TileSize = 6f, TerrainLayer = 0, Placement = FoliagePlacement.Auto,
        }));

        // Trees: a trunk layer and a crown layer with the same seed and rules, so each crown sits on its trunk.
        var treeRules = new ScatterBrushSettings
        {
            Density = TreeDensity, SlopeMax = 30f, HeightMin = 9f, HeightMax = 48f, ScaleMin = 0.75f, ScaleMax = 1.4f, RandomYaw = 360f,
        };
        var bark = ShowcaseAssets.Material(app.Resources.Get<ShowcaseAssets>().Bark, new Color(190, 170, 150)); // ambientCG Bark012
        var trunk = ScatterPrototype.ForMesh(Trunk(meshes), bark, "trunk");
        var crown = ScatterPrototype.ForMesh(Crown(meshes), new Material(new Color(46, 84, 50)) { Roughness = 0.9f }, "crown");
        trunk.DrawDistance = crown.DrawDistance = 420f;
        trunk.FadeDistance = crown.FadeDistance = 40f;
        // M24 A3: the crowns' branches bend and their leaves flutter in the world wind (Wind), on top of the trees' sway.
        var crownWind = new WindResponse(0f, branch: 0.12f, flutter: 0.04f);
        foreach (var (name, prototype, wind) in new[] { ("Tree trunks", trunk, default(WindResponse)), ("Tree crowns", crown, crownWind) })
            state.Layers.Add(Layer(app, valley, name, new FoliageLayer(treeRules, new FoliagePrototype(prototype) { Stiffness = 12f, BendHeight = 10f, Wind = wind })
            {
                Seed = 22, TileSize = 32f, CastShadows = true, Placement = FoliagePlacement.Auto, ExclusionGroup = 1,
            }));

        // Clearings: the huts and the campfire (grass and trees), the village and the plinth (trees only).
        for (var i = 0; i < 3; i++)
        {
            var at = Valley.Village + new Vector3(i * 9f - 6f, 0, i * 7f - 9f);
            Clearing(app, at with { Y = ground(at.X, at.Z) }, 3.6f, uint.MaxValue);
        }
        var fire = new Vector3(Valley.Village.X - 6f, 0, Valley.Village.Z + 4f);
        Clearing(app, fire with { Y = ground(fire.X, fire.Z) }, 1.6f, uint.MaxValue);
        Clearing(app, Valley.Plinth, 5.5f, uint.MaxValue);
        Clearing(app, Valley.Village, 22f, 1u << 1);
        Clearing(app, Valley.Plinth, 12f, 1u << 1);
    }

    private static Entity Layer(App app, Entity valley, string name, FoliageLayer layer)
    {
        var e = app.World.CreateEntity(new Transform3D(), layer, new Name(name));
        valley.AddChild(e); // a layer scatters on its own or its parent's terrain
        return e;
    }

    private static void Clearing(App app, Vector3 at, float radius, uint mask) =>
        app.World.CreateEntity(new Transform3D(at), new FoliageExclusion(radius) { Mask = mask }, new Name("Clearing"));

    /// <summary>Switches every layer between the GPU (where it can run) and the CPU.</summary>
    public static void SetGpu(App app, bool gpu)
    {
        foreach (var e in app.Resources.Get<FoliageState>().Layers)
            if (e.IsAlive) e.Get<FoliageLayer>().Placement = gpu ? FoliagePlacement.Auto : FoliagePlacement.Cpu;
    }

    /// <summary>A clump of three tapered blades (0.5 m), leaning outwards, four segments each so they bend smoothly.</summary>
    private static Mesh Grass(Meshes meshes)
    {
        const int blades = 3, segments = 4;
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();
        for (var b = 0; b < blades; b++)
        {
            var yaw = b * MathF.Tau / blades + 0.4f;
            var across = new Vector3(MathF.Cos(yaw), 0, MathF.Sin(yaw));
            var lean = new Vector3(-across.Z, 0, across.X) * 0.18f;
            var height = 0.42f + 0.12f * b / blades;
            var root = lean * 0.15f;
            var first = positions.Count;
            for (var s = 0; s <= segments; s++)
            {
                var t = (float)s / segments;
                var width = 0.045f * (1f - t * 0.9f);
                var center = root + lean * (t * t) + new Vector3(0, height * t, 0);
                positions.Add(center - across * width);
                positions.Add(center + across * width);
                // Normals lean up: grass lit like a lawn, not like flat cards.
                var n = Vector3.Normalize(Vector3.Normalize(lean) * 0.6f + Vector3.UnitY);
                normals.Add(n);
                normals.Add(n);
                uvs.Add(new Vector2(0, 1 - t));
                uvs.Add(new Vector2(1, 1 - t));
            }
            for (var s = 0; s < segments; s++)
            {
                var i = first + s * 2;
                indices.AddRange([i, i + 1, i + 2, i + 1, i + 3, i + 2]);
            }
        }
        return meshes.Create([.. positions], [.. normals], [.. uvs], [.. indices]);
    }

    /// <summary>A tree's trunk: a 0.25 m cylinder 4 m tall, its bark texture wrapped twice around and repeating every 1.5 m up.</summary>
    private static Mesh Trunk(Meshes meshes)
    {
        const int slices = 8;
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();
        for (var i = 0; i <= slices; i++)
        {
            var a = i * MathF.Tau / slices;
            var n = new Vector3(MathF.Cos(a), 0, MathF.Sin(a));
            positions.Add(n * 0.25f);
            positions.Add(n * 0.18f + new Vector3(0, 4f, 0));
            normals.Add(n);
            normals.Add(n);
            uvs.Add(new Vector2(2f * i / slices, 4f / 1.5f));
            uvs.Add(new Vector2(2f * i / slices, 0f));
        }
        for (var i = 0; i < slices; i++)
        {
            var b = i * 2;
            indices.AddRange([b, b + 1, b + 2, b + 1, b + 3, b + 2]);
        }
        return meshes.Create([.. positions], [.. normals], [.. uvs], [.. indices]);
    }

    /// <summary>A tree's crown: two stacked cones from 2 m to 10 m.</summary>
    private static Mesh Crown(Meshes meshes)
    {
        const int slices = 12;
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new List<int>();
        foreach (var (bottom, top, radius) in new[] { (2f, 7.5f, 2.6f), (5.5f, 10f, 1.8f) })
        {
            for (var i = 0; i < slices; i++)
            {
                float a0 = i * MathF.Tau / slices, a1 = (i + 1) * MathF.Tau / slices, am = (a0 + a1) * 0.5f;
                var b = positions.Count;
                positions.Add(new Vector3(MathF.Cos(a0) * radius, bottom, MathF.Sin(a0) * radius));
                positions.Add(new Vector3(0, top, 0));
                positions.Add(new Vector3(MathF.Cos(a1) * radius, bottom, MathF.Sin(a1) * radius));
                normals.Add(Vector3.Normalize(new Vector3(MathF.Cos(a0), 0.6f, MathF.Sin(a0))));
                normals.Add(Vector3.Normalize(new Vector3(MathF.Cos(am), 0.6f, MathF.Sin(am))));
                normals.Add(Vector3.Normalize(new Vector3(MathF.Cos(a1), 0.6f, MathF.Sin(a1))));
                indices.AddRange([b, b + 1, b + 2]);
                // The underside.
                var c = positions.Count;
                positions.Add(new Vector3(0, bottom, 0));
                positions.Add(new Vector3(MathF.Cos(a0) * radius, bottom, MathF.Sin(a0) * radius));
                positions.Add(new Vector3(MathF.Cos(a1) * radius, bottom, MathF.Sin(a1) * radius));
                for (var k = 0; k < 3; k++) normals.Add(-Vector3.UnitY);
                indices.AddRange([c, c + 1, c + 2]);
            }
        }
        return meshes.Create([.. positions], [.. normals], [], [.. indices]);
    }
}
