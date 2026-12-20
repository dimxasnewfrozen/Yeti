using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Graphics;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Showcase;

/// <summary>
/// The scene, all procedural (no downloaded assets yet; see CREDITS.md): a 320 m valley terrain with a stream along its
/// floor, three huts with lanterns, a campfire, scattered trees and rocks, and a plinth of material spheres (gold, copper,
/// chrome, plastic and rubber) inside a reflection probe. The sun, sky, ambient light and fog follow a <see cref="TimeOfDay"/>.
/// </summary>
internal static class Valley
{
    /// <summary>The terrain's size (m), samples per side and height range (m).</summary>
    public const float Size = 320f, HeightScale = 70f;

    /// <summary>Where the huts stand (world, on the valley's east bank).</summary>
    public static readonly Vector3 Village = new(22f, 0f, 10f);

    /// <summary>The material spheres' plinth (world, ground level is added at startup).</summary>
    public static readonly Vector3 Plinth = new(10f, 0f, 22f);

    public static void Add(App app, ShowcaseOptions options)
    {
        app.OnStartup(a =>
        {
            var lighting = a.Resources.Get<Lighting>();
            if (options.Classic) lighting.Model = LightingModel.Classic;
            lighting.Fog = new Fog(Color.White, 90f, 320f); // the sky's horizon colours it
            a.World.CreateEntity(new Transform3D(), new DirectionalLight(Color.White, 1f) { CastShadows = true }, new Name("Sun"));
            a.World.CreateEntity(new TimeOfDay(options.Hour), new Name("Time of day"));

            var assets = a.Resources.Get<AssetServer>();
            var terrain = TerrainAsset.LoadNow(assets, $"yeti:terrain/flat?samples=257&size={Size}&height={HeightScale}&chunk=32");
            if (terrain.TryGet(assets, out var data)) Shape(data);
            a.World.CreateEntity(new Transform3D(new Vector3(-Size / 2, 0, -Size / 2)), new Terrain(terrain), new Name("Valley"));

            var meshes = a.Resources.Get<Meshes>();
            var textures = a.Resources.Get<Textures>();
            var queries = a.Resources.Get<TerrainQueries>();
            float Ground(float x, float z) => queries.SampleHeight(new Vector3(x, 0, z), out var h) ? h : 0f;

            Stream(a, meshes);
            var bricks = Bricks(textures);
            for (var i = 0; i < 3; i++)
            {
                var at = Village + new Vector3(i * 9f - 6f, 0, i * 7f - 9f);
                Hut(a, meshes, bricks, at with { Y = Ground(at.X, at.Z) }, yaw: -0.4f + i * 0.35f);
            }
            var fire = new Vector3(Village.X - 6f, 0, Village.Z + 4f);
            Campfire(a, meshes, fire with { Y = Ground(fire.X, fire.Z) });
            var plinth = Plinth with { Y = Ground(Plinth.X, Plinth.Z) };
            Spheres(a, meshes, plinth);
            Trees(a, meshes, Ground);

            // A reflection probe around the spheres, baked once the sky is (and again when the time of day moves: Panel).
            var probe = a.World.CreateEntity(new Transform3D(plinth + new Vector3(0, 3f, 0)),
                new ReflectionProbe { Size = new Vector3(18f, 8f, 18f), BlendDistance = 2f }, new Name("Probe"));
            a.Resources.Get<ReflectionProbes>().Bake(probe);
        });
    }

    /// <summary>The valley's height at a world point: a U-shaped valley along Z, rolling hills, a carved stream bed.</summary>
    public static float Height(float x, float z)
    {
        var across = MathF.Abs(x + 6f * MathF.Sin(z * 0.02f)) / (Size * 0.5f); // 0 on the floor's middle line, 1 at the edge
        var walls = 52f * MathF.Pow(across, 1.7f);
        var hills = 3.5f * MathF.Sin(x * 0.045f + 1.3f) * MathF.Cos(z * 0.037f) + 2f * MathF.Sin(z * 0.08f + x * 0.03f);
        var bed = MathF.Max(0f, 1f - MathF.Abs(x + 6f * MathF.Sin(z * 0.02f)) / 7f);
        return Math.Clamp(8f + walls + hills * (0.3f + across) - 2.5f * bed * bed, 0f, HeightScale);
    }

    private static void Shape(TerrainData data)
    {
        var cell = data.CellSize;
        data.Layers =
        [
            new TerrainLayer { Tint = new Color(88, 124, 58) },   // grass
            new TerrainLayer { Tint = new Color(122, 118, 110) }, // rock
            new TerrainLayer { Tint = new Color(150, 128, 92) },  // sand and dirt by the stream
            new TerrainLayer { Tint = new Color(235, 238, 242) }, // snow
        ];
        for (var z = 0; z < data.SamplesZ; z++)
            for (var x = 0; x < data.SamplesX; x++)
                data.SetHeight(x, z, Height(x * cell.X - Size / 2, z * cell.Y - Size / 2));
        data.MarkHeightsChanged();
        for (var z = 0; z < data.SplatDepth; z++)
            for (var x = 0; x < data.SplatWidth; x++)
            {
                var wx = x * Size / (data.SplatWidth - 1) - Size / 2;
                var wz = z * Size / (data.SplatDepth - 1) - Size / 2;
                var h = Height(wx, wz);
                var n = data.SampleNormal(wx + Size / 2, wz + Size / 2);
                var rock = Math.Clamp((0.92f - n.Y) * 8f, 0f, 1f);
                var sand = Math.Clamp(1f - (h - 6f) / 2.5f, 0f, 1f);
                var snow = Math.Clamp((h - 50f) / 6f, 0f, 1f) * (1f - rock * 0.6f);
                var grass = MathF.Max(0f, 1f - rock - sand - snow);
                data.SetWeight(x, z, 0, (byte)(grass * 255));
                data.SetWeight(x, z, 1, (byte)(rock * 255));
                data.SetWeight(x, z, 2, (byte)(sand * 255));
                data.SetWeight(x, z, 3, (byte)(snow * 255));
            }
        data.MarkSplatChanged();
    }

    /// <summary>The stream: a glossy dark-blue strip following the valley floor, a little above the carved bed.</summary>
    private static void Stream(App app, Meshes meshes)
    {
        const int segments = 64;
        var positions = new Vector3[(segments + 1) * 2];
        var normals = new Vector3[positions.Length];
        var uvs = new Vector2[positions.Length];
        for (var i = 0; i <= segments; i++)
        {
            var z = -Size / 2 + Size * i / segments;
            var x = -6f * MathF.Sin(z * 0.02f);
            var y = Height(x, z) + 1.2f;
            positions[i * 2] = new Vector3(x - 4f, y, z);
            positions[i * 2 + 1] = new Vector3(x + 4f, y, z);
            normals[i * 2] = normals[i * 2 + 1] = Vector3.UnitY;
            uvs[i * 2] = new Vector2(0, i);
            uvs[i * 2 + 1] = new Vector2(1, i);
        }
        var indices = new int[segments * 6];
        for (var i = 0; i < segments; i++)
        {
            var b = i * 2;
            indices[i * 6] = b;
            indices[i * 6 + 1] = b + 2;
            indices[i * 6 + 2] = b + 1;
            indices[i * 6 + 3] = b + 1;
            indices[i * 6 + 4] = b + 2;
            indices[i * 6 + 5] = b + 3;
        }
        var water = new Material(new Color(28, 52, 64, 210)) { Roughness = 0.06f };
        app.World.CreateEntity(new Transform3D(), new MeshRenderer(meshes.Create(positions, normals, uvs, indices), water) { CastShadows = false },
            new Name("Stream"));
    }

    /// <summary>A procedural brick normal map (256², OpenGL convention): bevelled bricks with mortar joints.</summary>
    private static Texture Bricks(Textures textures)
    {
        const int size = 256;
        var pixels = new Color[size * size];
        var heights = new float[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var row = y / 32;
                var bx = (x + (row % 2) * 32) % 64;
                var by = y % 32;
                var edge = MathF.Min(MathF.Min(bx, 63 - bx), MathF.Min(by, 31 - by));
                var grain = 0.15f * MathF.Sin(x * 0.9f + y * 0.4f) * MathF.Sin(y * 1.3f - x * 0.2f);
                heights[y * size + x] = Math.Clamp(edge / 4f, 0f, 1f) + grain * 0.2f;
            }
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var dx = heights[y * size + (x + 1) % size] - heights[y * size + (x + size - 1) % size];
                var dy = heights[(y + 1) % size * size + x] - heights[(y + size - 1) % size * size + x];
                var n = Vector3.Normalize(new Vector3(-dx * 2f, dy * 2f, 1f)); // rows go down the image, +Y (green) up
                pixels[y * size + x] = new Color((byte)((n.X * 0.5f + 0.5f) * 255), (byte)((n.Y * 0.5f + 0.5f) * 255), (byte)((n.Z * 0.5f + 0.5f) * 255));
            }
        var texture = textures.Create(size, size, pixels);
        textures.SetFilter(texture, TextureFilter.Bilinear);
        return texture;
    }

    private static void Hut(App app, Meshes meshes, Texture bricks, Vector3 at, float yaw)
    {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        var hut = app.World.CreateEntity(new Transform3D(at, rotation), new Name("Hut"));
        var wall = new Material(new Color(176, 150, 120)) { NormalMap = bricks, Roughness = 0.85f };
        var wood = new Material(new Color(110, 78, 50)) { Roughness = 0.7f };
        var roof = new Material(new Color(120, 58, 44)) { Roughness = 0.6f };
        Child(app, hut, meshes.Cube(), wall, new Vector3(0, 1.4f, 0), new Vector3(5f, 2.8f, 4f));
        Child(app, hut, meshes.Cube(), wood, new Vector3(0, 1f, 2.02f), new Vector3(1.1f, 2f, 0.1f)); // the door
        Child(app, hut, Prism(meshes), roof, new Vector3(0, 2.8f, 0), new Vector3(5.8f, 1.8f, 4.8f));
        // A lantern by the door: a glowing glass ball and a warm point light, which carries the night.
        var lamp = new Material(new Color(255, 214, 150)) { EmissiveColor = new Color(255, 170, 80), EmissiveIntensity = 4f, Roughness = 0.2f };
        Child(app, hut, meshes.Sphere(0.15f, 8, 12), lamp, new Vector3(0.9f, 2.1f, 2.25f), Vector3.One);
        var light = app.World.CreateEntity(new Transform3D(new Vector3(0.9f, 2.1f, 2.6f)), new PointLight(new Color(255, 170, 90), 1.6f, 9f), new Name("Lantern"));
        hut.AddChild(light);
    }

    private static void Child(App app, Entity parent, Mesh mesh, Material material, Vector3 position, Vector3 scale)
    {
        var e = app.World.CreateEntity(new Transform3D(position, null, scale), new MeshRenderer(mesh, material));
        parent.AddChild(e);
    }

    /// <summary>A unit roof: a triangular prism 1 wide (X), 1 high, 1 deep (Z), its base at y = 0.</summary>
    private static Mesh Prism(Meshes meshes)
    {
        Vector3 l0 = new(-0.5f, 0, -0.5f), r0 = new(0.5f, 0, -0.5f), t0 = new(0, 1, -0.5f);
        Vector3 l1 = new(-0.5f, 0, 0.5f), r1 = new(0.5f, 0, 0.5f), t1 = new(0, 1, 0.5f);
        var left = Vector3.Normalize(new Vector3(-1, 0.5f, 0));
        var right = Vector3.Normalize(new Vector3(1, 0.5f, 0));
        Vector3[] p = [l0, t0, t1, l1, r0, r1, t1, t0, l0, r0, t0, l1, t1, r1];
        Vector3[] n = [left, left, left, left, right, right, right, right, -Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        Vector2[] uv = [new(0, 1), new(0.5f, 0), new(0.5f, 0), new(0, 1), new(1, 1), new(1, 1), new(0.5f, 0), new(0.5f, 0), new(0, 1), new(1, 1), new(0.5f, 0), new(0, 1), new(0.5f, 0), new(1, 1)];
        int[] i = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6, 8, 10, 9, 11, 13, 12];
        return meshes.Create(p, n, uv, i);
    }

    private static void Campfire(App app, Meshes meshes, Vector3 at)
    {
        var fire = app.World.CreateEntity(new Transform3D(at), new Name("Campfire"));
        var stone = new Material(new Color(110, 106, 100)) { Roughness = 0.9f };
        for (var k = 0; k < 8; k++)
        {
            var a = k * MathF.Tau / 8;
            Child(app, fire, meshes.Sphere(0.25f, 6, 8), stone, new Vector3(MathF.Cos(a) * 0.9f, 0.1f, MathF.Sin(a) * 0.9f), new Vector3(1f, 0.7f, 1f));
        }
        var embers = new Material(new Color(255, 120, 40)) { EmissiveColor = new Color(255, 110, 30), EmissiveIntensity = 3f };
        Child(app, fire, meshes.Sphere(0.35f, 8, 10), embers, new Vector3(0, 0.15f, 0), new Vector3(1f, 0.5f, 1f));
        var light = app.World.CreateEntity(new Transform3D(new Vector3(0, 0.8f, 0)), new PointLight(new Color(255, 140, 60), 2.2f, 12f) { CastShadows = true },
            new Name("Fire light"));
        fire.AddChild(light);
    }

    /// <summary>Five spheres on a stone plinth: gold, copper, chrome, red plastic and black rubber.</summary>
    private static void Spheres(App app, Meshes meshes, Vector3 at)
    {
        var plinth = app.World.CreateEntity(new Transform3D(at + new Vector3(0, 0.25f, 0), null, new Vector3(9f, 0.5f, 2f)),
            new MeshRenderer(meshes.Cube(), new Material(new Color(150, 146, 140)) { Roughness = 0.8f }), new Name("Plinth"));
        _ = plinth;
        (Color Color, float Metallic, float Roughness, string Name)[] balls =
        [
            (new Color(255, 200, 90), 1f, 0.25f, "Gold"),
            (new Color(240, 160, 120), 1f, 0.45f, "Copper"),
            (new Color(230, 232, 236), 1f, 0.05f, "Chrome"),
            (new Color(200, 40, 36), 0f, 0.3f, "Plastic"),
            (new Color(30, 30, 32), 0f, 0.9f, "Rubber"),
        ];
        var sphere = meshes.Sphere(0.7f, 24, 32);
        for (var i = 0; i < balls.Length; i++)
        {
            var b = balls[i];
            app.World.CreateEntity(new Transform3D(at + new Vector3(-3.6f + i * 1.8f, 1.2f, 0)),
                new MeshRenderer(sphere, new Material(b.Color) { Metallic = b.Metallic, Roughness = b.Roughness }), new Name(b.Name));
        }
    }

    /// <summary>About 220 conifers on the valley's slopes (seeded), keeping clear of the stream, the huts and the plinth.</summary>
    private static void Trees(App app, Meshes meshes, Func<float, float, float> ground)
    {
        var crown = Cone(meshes);
        var trunk = meshes.Cylinder(0.25f, 1f, 8);
        var needles = new Material(new Color(46, 84, 50)) { Roughness = 0.9f };
        var bark = new Material(new Color(84, 62, 44)) { Roughness = 0.9f };
        var random = new Random(22);
        var placed = 0;
        for (var attempt = 0; attempt < 3000 && placed < 220; attempt++)
        {
            var x = (float)(random.NextDouble() - 0.5) * (Size - 30f);
            var z = (float)(random.NextDouble() - 0.5) * (Size - 30f);
            var y = ground(x, z);
            if (y < 9f || y > 48f) continue; // not in the stream bed, not on the snow
            if (Vector2.Distance(new Vector2(x, z), new Vector2(Village.X, Village.Z)) < 22f) continue;
            if (Vector2.Distance(new Vector2(x, z), new Vector2(Plinth.X, Plinth.Z)) < 12f) continue;
            var height = 6f + (float)random.NextDouble() * 6f;
            var tree = app.World.CreateEntity(new Transform3D(new Vector3(x, y, z), Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)random.NextDouble() * MathF.Tau)),
                new Name("Tree"));
            Child(app, tree, trunk, bark, Vector3.Zero, new Vector3(1f, height * 0.4f, 1f));
            Child(app, tree, crown, needles, new Vector3(0, height * 0.25f, 0), new Vector3(height * 0.32f, height * 0.8f, height * 0.32f));
            placed++;
        }
    }

    /// <summary>A unit cone (radius 1, height 1, base at y = 0), smooth-shaded, with a base.</summary>
    private static Mesh Cone(Meshes meshes)
    {
        const int slices = 12;
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();
        for (var i = 0; i < slices; i++)
        {
            float a0 = i * MathF.Tau / slices, a1 = (i + 1) * MathF.Tau / slices, am = (a0 + a1) * 0.5f;
            var b = positions.Count;
            positions.Add(new Vector3(MathF.Cos(a0), 0, MathF.Sin(a0)));
            positions.Add(new Vector3(0, 1, 0));
            positions.Add(new Vector3(MathF.Cos(a1), 0, MathF.Sin(a1)));
            normals.Add(Vector3.Normalize(new Vector3(MathF.Cos(a0), 0.7f, MathF.Sin(a0))));
            normals.Add(Vector3.Normalize(new Vector3(MathF.Cos(am), 0.7f, MathF.Sin(am))));
            normals.Add(Vector3.Normalize(new Vector3(MathF.Cos(a1), 0.7f, MathF.Sin(a1))));
            uvs.Add(new Vector2(0, 1));
            uvs.Add(new Vector2(0.5f, 0));
            uvs.Add(new Vector2(1, 1));
            indices.Add(b);
            indices.Add(b + 1);
            indices.Add(b + 2);
            // The base.
            var c = positions.Count;
            positions.Add(Vector3.Zero);
            positions.Add(new Vector3(MathF.Cos(a0), 0, MathF.Sin(a0)));
            positions.Add(new Vector3(MathF.Cos(a1), 0, MathF.Sin(a1)));
            for (var k = 0; k < 3; k++)
            {
                normals.Add(-Vector3.UnitY);
                uvs.Add(Vector2.Zero);
            }
            indices.Add(c);
            indices.Add(c + 1);
            indices.Add(c + 2);
        }
        return meshes.Create([.. positions], [.. normals], [.. uvs], [.. indices]);
    }
}
