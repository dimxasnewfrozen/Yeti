using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Transforms;

namespace MyGame;

/// <summary>Grows trees and grass on every terrain, and sets the light and the wind. Add it in Program.cs.</summary>
public sealed class ForestPlugin : IPlugin
{
    public void Build(App app)
    {
        app.Resources.Get<Wind>().Strength = 1.2f;                               // the trees'
        app.Resources.Get<FoliageSettings>().WindStrength = 0.1f;                // the grass's
        var lighting = app.Resources.Get<Lighting>();
        lighting.Shadows = lighting.Shadows with { Distance = 90f, Cascades = 4 };
        lighting.VolumetricFog = new VolumetricFog { Mode = VolumetricFogMode.Auto, Density = 0.006f, HeightFalloff = 0.1f };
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
