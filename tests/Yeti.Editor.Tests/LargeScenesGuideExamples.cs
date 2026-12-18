using System.Numerics;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Physics3D;
using Yeti.Scatter;
using Yeti.Transforms;

namespace Yeti.Editor.Tests;

/// <summary>
/// The snippets of docs/guides/large-scenes.md, compiled so the guide stays correct (the GPU ones aren't run; the
/// procedural placement one is).
/// </summary>
public class LargeScenesGuideExamples
{
    internal static void Lod(App app) =>
        app.OnStartup(a =>
        {
            var meshes = a.Resources.Get<Meshes>();
            var lod = LodGroup.FromMeshes((meshes.Sphere(1f, 32, 32), 0.3f), (meshes.Sphere(1f, 12, 12), 0.1f), (meshes.Sphere(1f, 6, 6), 0.02f));
            lod.FadeBand = 0.1f;
            a.World.CreateEntity(new Transform3D(new Vector3(0, 1, -20)), new MeshRenderer(default, new Material(Color.Gold)), lod);
        });

    internal static void ModelLods(App app) =>
        app.OnStartup(a =>
        {
            var tree = a.Resources.Get<Models>().Load("tree.glb");
            var lod = LodGroup.FromModels((tree, 0.25f), (tree, 0.08f), (tree, 0.03f));
            lod.Impostor = true;
            a.World.CreateEntity(new Transform3D(new Vector3(8, 0, -30)), new ModelRenderer(tree), lod);
        });

    internal static void ImpostorSettings(App app) =>
        app.OnStartup(a =>
        {
            var impostors = a.Resources.Get<Impostors>();
            impostors.Views = 12;
            impostors.Resolution = 512;
            impostors.AlphaCutoff = 0.4f;
        });

    internal static void Cutout(App app) =>
        app.OnStartup(a =>
        {
            var leaves = a.Resources.Get<Textures>().Load("leaves.png");
            var material = new Material(Color.White, leaves) { AlphaCutoff = 0.5f, TwoSided = true };
            a.World.CreateEntity(new Transform3D(new Vector3(0, 2, -5)), new MeshRenderer(a.Resources.Get<Meshes>().Plane(2, 2), material));
        });

    internal static void Scatter(App app) =>
        app.OnStartup(a =>
        {
            var meshes = a.Resources.Get<Meshes>();
            var rock = ScatterPrototype.ForMesh(meshes.Sphere(0.6f, 12, 12), new Material(new Color(120, 116, 110)), "Rock");
            rock.Lod.Level0.Threshold = 0.05f;
            rock.Lod.Level1 = new LodLevel(meshes.Sphere(0.6f, 6, 6), 0.01f);
            rock.Lod.FadeBand = 0.2f;
            rock.DrawDistance = 150f;

            var data = ScatterAsset.LoadNow(a.Resources.Get<AssetServer>(), "level1.scatter");
            a.World.CreateEntity(new Transform3D(), new ScatterRenderer(data, rock));
        });

    [Fact]
    public void Procedural_placement_from_the_guide_runs()
    {
        var path = Path.Combine(Path.GetTempPath(), "yeti-guide-" + Guid.NewGuid().ToString("N"), "forest.scatter");
        try
        {
            var data = new ScatterData(chunkSize: 32f);
            var random = new ScatterRandom(seed: 7);
            var placed = new List<ScatterInstance>();
            var rules = new ScatterBrushSettings { Radius = 10f, Density = 0.03f, Spacing = 3f, SlopeMax = 30f, ScaleMin = 0.8f, ScaleMax = 1.3f };
            ScatterSurfaceProbe ground = (Vector2 xz, out Vector3 point, out Vector3 normal) =>
            {
                point = new Vector3(xz.X, MathF.Sin(xz.X * 0.05f) * 3f, xz.Y);
                normal = Vector3.UnitY;
                return true;
            };
            for (var x = -200f; x <= 200f; x += 16f)
                for (var z = -200f; z <= 200f; z += 16f)
                {
                    placed.Clear();
                    ScatterPlacement.Place(new Vector3(x, 0, z), rules, [new ScatterChoice(0, 3f), new ScatterChoice(1, 1f)], ref random, ground, data, placed);
                    data.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(placed));
                }
            data.Save(path);
            Assert.InRange(data.Count, 3000, 6000); // 0.03/m² over ~170,000 m², less the spacing misses
            Assert.Equal(data.Count, ScatterData.Read(File.ReadAllBytes(path)).Count);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { }
        }
    }

    internal static void Colliders(Entity forest, Entity player, ScatterAsset data)
    {
        forest.Add(new ScatterColliders(data, Collider3D.Capsule(0.3f, 6f, new Vector3(0, 3, 0)), Collider3D.Sphere(0.6f)));
        player.AddTag<ScatterFocus>();
    }

    internal static void Surfaces(App app) =>
        app.OnStartup(a => a.Resources.Get<EditorSurfaces>().Add(
            (Vector3 origin, Vector3 direction, float max, out float distance, out Vector3 normal) =>
            {
                distance = direction.Y < -1e-6f ? -origin.Y / direction.Y : -1f;
                normal = Vector3.UnitY;
                return distance >= 0 && distance <= max;
            }));
}
