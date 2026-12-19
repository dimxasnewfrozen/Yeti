using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Assets;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Transforms;

/// <summary>
/// M18 in the 3D sandbox (client only, <c>--forest</c>): a few thousand trees and rocks scattered over rolling hills
/// around the play area. Not entities: one <see cref="ScatterRenderer"/> draws a <see cref="ScatterData"/> placed by
/// <see cref="ScatterPlacement"/> with the sample's own height function as the surface probe. The trees have three mesh
/// levels (crossed leaf cards with an alpha-cutout, two-sided texture) and a billboard impostor; the rocks two levels and
/// fade out with distance. Everything is made procedurally here.
/// With <c>--terrain</c> too, the forest grows on the sandbox's terrain instead: no hills mesh, and the probe is the
/// engine's <see cref="ScatterPlacement.OnTerrain(TerrainQueries)"/>, so every instance sits on the terrain's triangles.
/// </summary>
/// <remarks>
/// Keys: L turns LOD off and on (off draws every instance at full detail), I turns impostors off and on. Flags:
/// <c>--no-lod</c>, <c>--no-impostors</c> start with them off, <c>--bench</c> logs the average frame time (with <c>--smoke 6</c>).
/// </remarks>
internal static class Forest
{
    /// <summary>The hills' half extent (m): the forest covers [-Extent, Extent]² outside the play area.</summary>
    public const float Extent = 170f;

    /// <summary>Inside this radius the ground is flat and empty (the sandbox's play area).</summary>
    public const float Clearing = 26f;

    public static void Add(App app, string[] args)
    {
        if (!args.Contains("--forest")) return;
        var bench = args.Contains("--bench");
        if (args.Contains("--no-lod")) app.Resources.Get<Lods>().Enabled = false;
        if (args.Contains("--no-impostors")) app.Resources.Get<Lods>().ImpostorsEnabled = false;
        // --lod-level N (hidden, for screenshots): force every object to level N (3 is the trees' impostor).
        var forceAt = Array.IndexOf(args, "--lod-level");
        if (forceAt >= 0 && forceAt + 1 < args.Length) app.Resources.Get<Lods>().ForceLevel = int.Parse(args[forceAt + 1], CultureInfo.InvariantCulture);
        app.OnStartup(a => Setup(a, args));
        app.AddSystem(Phase.Update, new ForestKeysSystem(app, bench));
    }

    /// <summary>The hills: flat (just under the play area's ground) inside the clearing, rolling outside.</summary>
    public static float Height(float x, float z)
    {
        var r = MathF.Sqrt(x * x + z * z);
        var t = Math.Clamp((r - Clearing) / 30f, 0f, 1f);
        t = t * t * (3f - 2f * t);
        var hills = 5f * MathF.Sin(x * 0.021f) * MathF.Cos(z * 0.017f) + 2.5f * MathF.Sin(x * 0.053f + z * 0.041f) + 1.2f * MathF.Cos(z * 0.09f - x * 0.03f);
        return -0.05f + t * (hills + 4f);
    }

    private static Vector3 Normal(float x, float z)
    {
        const float e = 0.5f;
        var dx = Height(x + e, z) - Height(x - e, z);
        var dz = Height(x, z + e) - Height(x, z - e);
        return Vector3.Normalize(new Vector3(-dx, 2f * e, -dz));
    }

    private static void Setup(App app, string[] args)
    {
        var meshes = app.Resources.Get<Meshes>();
        var textures = app.Resources.Get<Textures>();
        var assets = app.Resources.Get<AssetServer>();
        var lighting = app.Resources.Get<Lighting>();

        // A wide view: fog far out, shadows over 80 m in four cascades.
        lighting.Fog = new Fog(new Color(178, 200, 222), 70f, 300f);
        lighting.Shadows = lighting.Shadows with { Distance = 80f, Cascades = 4, Resolution = 1024 };
        var impostors = app.Resources.Get<Impostors>();
        impostors.Resolution = 256;

        // The ground: the sandbox's terrain if there is one (--terrain), else the sample's own hills mesh.
        var terrains = app.Resources.Get<TerrainQueries>();
        var onTerrain = terrains.SampleHeight(new Vector3(30f, 0f, 30f), out _);
        if (onTerrain)
        {
            // Full terrain detail out to 4 chunks (~80 m) so the drawn hills match the heights the trees were placed at
            // (coarser levels skip vertices: trees past them can float or sink a little). The terrain is small: cheap.
            app.Resources.Get<TerrainRendering>().LodDistance = 4f;
        }
        else
        {
            app.World.CreateEntity(new Transform3D(), new MeshRenderer(HillsMesh(meshes), new Material(new Color(96, 128, 70))));
        }
        float GroundHeight(Vector3 p) => onTerrain && terrains.SampleHeight(p, out var h) ? h : Height(p.X, p.Z);

        // One texture for both: bark on the left half (opaque), leaves on the right (cut out).
        var atlas = textures.Create(256, 128, TreeTexture());
        textures.SetFilter(atlas, TextureFilter.Bilinear);
        var bark = new Material(Color.White, atlas) { AlphaCutoff = 0.5f, TwoSided = true };

        var tree = new ScatterPrototype
        {
            Name = "Fir",
            Material = bark,
            Lod = new LodGroup
            {
                Level0 = new LodLevel(TreeMesh(meshes, 6, 14, 12, 4), 0.24f), // ~2,700 triangles; about 35 m with the 60° camera
                Level1 = new LodLevel(TreeMesh(meshes, 4, 8, 6, 1), 0.12f),   // ~80 triangles; about 75 m
                Level2 = new LodLevel(TreeMesh(meshes, 2, 3, 3, 1), 0.07f),   // ~18 triangles; about 125 m
                Impostor = true,                                            // then a billboard, never culled
                FadeBand = 0.15f,
                Shadows = LodShadows.OneCoarser,
            },
        };
        var rock = new ScatterPrototype
        {
            Name = "Rock",
            Material = new Material(new Color(128, 124, 118)),
            DrawDistance = 160f,
            Lod = new LodGroup
            {
                Level0 = new LodLevel(RockMesh(meshes, 14, 1), 0.08f),
                Level1 = new LodLevel(RockMesh(meshes, 6, 1), 0.012f),      // culled below, fading out
                FadeBand = 0.25f,
            },
        };

        // Scatter the instances: a dab every 16 m over the hills, trees first, then rocks between them.
        var data = new ScatterData(32f);
        var placed = new List<ScatterInstance>();
        var random = new ScatterRandom(18);
        // On the terrain, the engine's terrain probe (the terrain's own triangles); else the hills' height function.
        var terrainProbe = ScatterPlacement.OnTerrain(terrains);
        ScatterSurfaceProbe probe = (Vector2 xz, out Vector3 point, out Vector3 normal) =>
        {
            if (xz.Length() <= Clearing + 4f || MathF.Abs(xz.X) >= Extent || MathF.Abs(xz.Y) >= Extent)
            {
                point = normal = default;
                return false;
            }
            if (onTerrain) return terrainProbe(xz, out point, out normal);
            point = new Vector3(xz.X, Height(xz.X, xz.Y), xz.Y);
            normal = Normal(xz.X, xz.Y);
            return true;
        };
        // Sunk a little: the trunk (0.28 m) stays in the ground on the downhill side of a 30° slope.
        var trees = new ScatterBrushSettings { Radius = 9f, Density = 0.03f, Spacing = 3.2f, ScaleMin = 0.75f, ScaleMax = 1.35f, SlopeMax = 30f, Offset = -0.2f };
        var rocks = new ScatterBrushSettings { Radius = 9f, Density = 0.01f, Spacing = 2f, ScaleMin = 0.4f, ScaleMax = 1.6f, AlignToNormal = 1f, SlopeMax = 60f, Offset = -0.25f };
        foreach (var (settings, prototype) in new[] { (trees, 0), (rocks, 1) })
            for (var x = -Extent; x <= Extent; x += 16f)
                for (var z = -Extent; z <= Extent; z += 16f)
                {
                    placed.Clear();
                    ScatterPlacement.Place(new Vector3(x, 0, z), settings, [new ScatterChoice(prototype, 1f)], ref random, probe, data, placed);
                    data.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(placed));
                }

        // Saved as a .scatter file (the format the editor's brush paints), then loaded as an asset like any other.
        var path = Path.Combine(assets.Root, "forest.scatter");
        data.Save(path);
        var handle = ScatterAsset.LoadNow(assets, path);
        var forest = app.World.CreateEntity(new Transform3D(), new ScatterRenderer(handle, tree, rock), new Name("Forest"));
#if DEBUG
        // --select-forest (hidden, for checks): the editor starts with the forest selected (its Scatter panel shows the brush).
        if (args.Contains("--select-forest")) app.Resources.Get<Yeti.Editor.EditorState>().Selected = forest;
#endif
        app.Log.LogInformation("forest: {Count} instances in {Chunks} chunks ({Path})", data.Count, data.Chunks.Count, path);

        // The same LOD as entities: a ring of trees around the clearing (LodGroup + MeshRenderer, batched per level), and
        // a few static robot statues whose far level is an impostor baked from the model (LodGroup + ModelRenderer).
        var ringGroup = tree.Lod;
        for (var i = 0; i < 24; i++)
        {
            var a = MathF.Tau * i / 24;
            var p = new Vector3(MathF.Cos(a) * 24f, 0, MathF.Sin(a) * 24f);
            app.World.CreateEntity(new Transform3D(p with { Y = GroundHeight(p) - 0.2f }, Quaternion.CreateFromAxisAngle(Vector3.UnitY, a * 3f), new Vector3(0.8f)),
                new MeshRenderer(tree.Lod.Level0.Mesh, bark), ringGroup);
        }
        try
        {
            var robot = app.Resources.Get<Models>().Load("robot.glb");
            for (var i = 0; i < 6; i++)
            {
                var p = new Vector3(-20f + i * 3f, 0, -18f);
                app.World.CreateEntity(new Transform3D(p with { Y = GroundHeight(p) }, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f * i), new Vector3(0.9f)),
                    new ModelRenderer(robot, new Color(200, 210, 230)),
                    new LodGroup { Level0 = new LodLevel(robot, 0.12f), Impostor = true, FadeBand = 0.2f });
            }
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
        {
            app.Log.LogWarning("forest: no robot statues: {Message}", e.Message);
        }

        // Start looking over the forest from a hill, unless --orbit says otherwise.
        if (Array.IndexOf(args, "--orbit") < 0)
            foreach (var chunk in app.World.Query<OrbitCamera>().Chunks)
                foreach (ref var o in chunk.Span1)
                {
                    o.Target = o.GoalTarget = new Vector3(0, GroundHeight(new Vector3(0, 0, -40)) + 4f, -40);
                    o.Yaw = o.GoalYaw = 0.35f;
                    o.Pitch = o.GoalPitch = 0.16f;
                    o.Distance = o.GoalDistance = 45f;
                }
    }

    // ---------------------------------------------------------------- procedural art

    private static Color[] TreeTexture()
    {
        const int w = 256, h = 128;
        var pixels = new Color[w * h];
        var rng = new Random(7);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < 128; x++) // bark: vertical streaks
            {
                var v = (byte)(70 + 25 * MathF.Sin(x * 0.7f + MathF.Sin(y * 0.15f) * 2f) + rng.Next(18));
                pixels[y * w + x] = new Color(v, (byte)(v * 0.72f), (byte)(v * 0.5f));
            }
        for (var y = 0; y < h; y++)
            for (var x = 128; x < w; x++) pixels[y * w + x] = new Color(40, 90, 40, 0); // leaf background: clear, leaf-coloured (no dark fringe)
        for (var i = 0; i < 260; i++) // needle clusters: little ellipses, denser toward the middle
        {
            var cx = 128 + 8 + rng.Next(112);
            var cy = 6 + rng.Next(116);
            var rx = 3 + rng.Next(6);
            var ry = 2 + rng.Next(3);
            var shade = 0.7f + 0.5f * (float)rng.NextDouble();
            var leaf = new Color((byte)(32 * shade), (byte)(92 * shade), (byte)(40 * shade));
            for (var y = -ry; y <= ry; y++)
                for (var x = -rx; x <= rx; x++)
                {
                    if (x * x * ry * ry + y * y * rx * rx > rx * rx * ry * ry) continue;
                    int px = cx + x, py = cy + y;
                    if (px >= 128 && px < w && py >= 0 && py < h) pixels[py * w + px] = leaf;
                }
        }
        return pixels;
    }

    /// <summary>A fir: a tapered trunk of <paramref name="sides"/> sides and <paramref name="layers"/> tiers of crossed leaf cards (<paramref name="cards"/> per tier, each <paramref name="detail"/>² quads).</summary>
    private static Mesh TreeMesh(Meshes meshes, int layers, int cards, int sides, int detail)
    {
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();
        const float height = 9f;
        // Trunk: bark half of the texture.
        for (var i = 0; i <= sides; i++)
        {
            var a = MathF.Tau * i / sides;
            var dir = new Vector3(MathF.Cos(a), 0, MathF.Sin(a));
            positions.Add(dir * 0.28f);
            positions.Add(dir * 0.06f + new Vector3(0, height * 0.85f, 0));
            normals.Add(dir);
            normals.Add(dir);
            uvs.Add(new Vector2(0.5f * i / sides, 1f));
            uvs.Add(new Vector2(0.5f * i / sides, 0f));
            if (i == sides) continue;
            var b = i * 2;
            indices.AddRange([b, b + 1, b + 2, b + 1, b + 3, b + 2]);
        }
        // Canopy: tiers of vertical cards turned around the trunk, narrower toward the top. Normals point out and up from
        // the trunk, so the canopy shades like a cone rather than like flat cards.
        for (var t = 0; t < layers; t++)
        {
            var bottom = 1.6f + t * (height - 2.4f) / layers;
            var top = Math.Min(height, bottom + (height - 1.2f) / layers * 1.9f);
            var half = 2.6f * (1f - (float)t / (layers + 0.5f));
            for (var c = 0; c < cards; c++)
            {
                var a = MathF.PI * c / cards + t * 0.4f;
                var across = new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * half;
                // A grid of (detail + 1)² vertices over the card, bent outward a little: full-detail cards are curved.
                var first = positions.Count;
                for (var v = 0; v <= detail; v++)
                    for (var u = 0; u <= detail; u++)
                    {
                        float fu = (float)u / detail, fv = (float)v / detail;
                        var width = 1f - 0.85f * fv; // narrower toward the tip
                        var along = across * ((fu * 2f - 1f) * width);
                        var droop = new Vector3(0, -0.35f * half * (fu - 0.5f) * (fu - 0.5f) * 4f * (1f - fv), 0);
                        var corner = along + new Vector3(0, bottom + (top - bottom) * fv, 0) + droop;
                        positions.Add(corner);
                        var outward = corner with { Y = 0 };
                        normals.Add(Vector3.Normalize(outward.LengthSquared() > 1e-4f ? outward + new Vector3(0, half * 0.8f, 0) : Vector3.UnitY));
                        uvs.Add(new Vector2(0.5f + 0.5f * fu, 1f - fv));
                    }
                for (var v = 0; v < detail; v++)
                    for (var u = 0; u < detail; u++)
                    {
                        int a0 = first + v * (detail + 1) + u, b0 = a0 + detail + 1;
                        indices.AddRange([a0, a0 + 1, b0 + 1, a0, b0 + 1, b0]);
                    }
            }
        }
        return meshes.Create(positions.ToArray(), normals.ToArray(), uvs.ToArray(), indices.ToArray());
    }

    /// <summary>A lumpy rock: a UV sphere of <paramref name="segments"/> segments pushed in and out by a few sines.</summary>
    private static Mesh RockMesh(Meshes meshes, int segments, float radius)
    {
        var rings = Math.Max(3, segments / 2);
        var positions = new List<Vector3>();
        var indices = new List<int>();
        for (var r = 0; r <= rings; r++)
        {
            var phi = MathF.PI * r / rings;
            for (var s = 0; s <= segments; s++)
            {
                var theta = MathF.Tau * (s % segments) / segments;
                var dir = new Vector3(MathF.Sin(phi) * MathF.Cos(theta), MathF.Cos(phi), MathF.Sin(phi) * MathF.Sin(theta));
                var bump = 1f + 0.18f * MathF.Sin(dir.X * 5f + 1f) * MathF.Cos(dir.Z * 4f) + 0.1f * MathF.Sin(dir.Y * 7f);
                positions.Add(dir * radius * bump * new Vector3(1.2f, 0.7f, 1f));
            }
        }
        for (var r = 0; r < rings; r++)
            for (var s = 0; s < segments; s++)
            {
                int a = r * (segments + 1) + s, b = a + segments + 1;
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        return meshes.Create(positions.ToArray(), [], [], indices.ToArray()); // smooth normals computed
    }

    /// <summary>The hills as one grid mesh (2 m cells).</summary>
    private static Mesh HillsMesh(Meshes meshes)
    {
        const int cells = 190;
        var size = Extent * 2f + 20f;
        var step = size / cells;
        var positions = new Vector3[(cells + 1) * (cells + 1)];
        var normals = new Vector3[positions.Length];
        var indices = new int[cells * cells * 6];
        for (var z = 0; z <= cells; z++)
            for (var x = 0; x <= cells; x++)
            {
                float px = -size / 2 + x * step, pz = -size / 2 + z * step;
                positions[z * (cells + 1) + x] = new Vector3(px, Height(px, pz), pz);
                normals[z * (cells + 1) + x] = Normal(px, pz);
            }
        var n = 0;
        for (var z = 0; z < cells; z++)
            for (var x = 0; x < cells; x++)
            {
                int a = z * (cells + 1) + x, b = a + cells + 1;
                indices[n++] = a; indices[n++] = b; indices[n++] = a + 1;
                indices[n++] = a + 1; indices[n++] = b; indices[n++] = b + 1;
            }
        return meshes.Create(positions, normals, [], indices);
    }

    /// <summary>L toggles LOD, I impostors; with --bench, logs the average frame time between seconds 2 and 5.9 (run with --smoke 6).</summary>
    private sealed class ForestKeysSystem(App a, bool bench) : GameSystem
    {
        private double _sum;
        private int _frames;
        private bool _logged;

        protected override void OnUpdate()
        {
            var devices = a.Resources.Get<InputDevices>();
            var lods = a.Resources.Get<Lods>();
            if (devices.WasKeyPressed(Key.L)) lods.Enabled = !lods.Enabled;
            if (devices.WasKeyPressed(Key.I)) lods.ImpostorsEnabled = !lods.ImpostorsEnabled;
            if (!bench || _logged) return;
            var t = a.Time.RealElapsed;
            if (t < 2.0) return; // past the startup hitches (shader compiles, the impostor bakes)
            _sum += a.Time.RealDelta;
            _frames++;
            if (t < 5.9) return;
            _logged = true;
            var stats = a.Resources.Get<RenderStats>();
            var ms = _sum / _frames * 1000.0;
            a.Log.LogInformation(
                "forest bench: LOD {Lod}, impostors {Impostors}: {Ms} ms/frame ({Fps} FPS) over {Frames} frames; last frame {Draws} draw calls ({Instanced} instanced with {Instances} instances), {Passes} shadow tiles, {Baked} impostors baked",
                lods.Enabled ? "on" : "off", lods.ImpostorsEnabled ? "on" : "off", ms.ToString("F2", CultureInfo.InvariantCulture),
                (1000.0 / ms).ToString("F0", CultureInfo.InvariantCulture), _frames, stats.DrawCalls, stats.InstancedDraws, stats.Instances,
                stats.ShadowPasses, a.Resources.Get<Impostors>().Count);
        }
    }
}
