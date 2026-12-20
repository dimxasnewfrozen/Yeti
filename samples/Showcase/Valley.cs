using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Graphics;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Showcase;

/// <summary>
/// The scene: a procedural 320 m valley terrain (ambientCG grass, rock and ground textures, CREDITS.md) with a stream along
/// its floor, three brick huts with lanterns and barrels, a stone fire pit, rocks along the banks (Poly Haven models), grass
/// and trees (foliage layers, <see cref="Foliage"/>), and a plinth of material spheres (gold, copper, chrome, plastic and
/// rubber) inside a reflection probe. The sun, sky, ambient light and fog follow a <see cref="TimeOfDay"/>.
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

            var looks = a.Resources.Insert(ShowcaseAssets.Load(a)); // the CC0 textures and models
            var assets = a.Resources.Get<AssetServer>();
            var terrain = TerrainAsset.LoadNow(assets, $"yeti:terrain/flat?samples=257&size={Size}&height={HeightScale}&chunk=32");
            if (terrain.TryGet(assets, out var data)) Shape(data);
            var valley = a.World.CreateEntity(new Transform3D(new Vector3(-Size / 2, 0, -Size / 2)), new Terrain(terrain), new Name("Valley"));

            var meshes = a.Resources.Get<Meshes>();
            var queries = a.Resources.Get<TerrainQueries>();
            float Ground(float x, float z) => queries.SampleHeight(new Vector3(x, 0, z), out var h) ? h : 0f;

            Stream(a, meshes);
            var hut = HutLook.Create(meshes, looks);
            for (var i = 0; i < 3; i++)
            {
                var at = Village + new Vector3(i * 9f - 6f, 0, i * 7f - 9f);
                Hut(a, meshes, hut, looks, at with { Y = Ground(at.X, at.Z) }, yaw: -0.4f + i * 0.35f);
            }
            var fire = new Vector3(Village.X - 6f, 0, Village.Z + 4f);
            Campfire(a, meshes, looks, fire with { Y = Ground(fire.X, fire.Z) });
            Rocks(a, looks);
            var plinth = Plinth with { Y = Ground(Plinth.X, Plinth.Z) };
            Spheres(a, meshes, plinth);
            Foliage.Add(a, valley, meshes, Ground); // M22 S7: GPU grass and trees
            if (options.CpuFoliage) Foliage.SetGpu(a, false);
            if (options.NoHiZ) a.Resources.Get<FoliageSettings>().HiZCulling = false;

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
            // ambientCG Grass004, Rock030 and Ground037 (CREDITS.md); snow stays a plain tint.
            new TerrainLayer("textures/grass_color.png", 3f) { NormalMap = "textures/grass_normal.png", Tint = new Color(200, 215, 185) },
            new TerrainLayer("textures/rock_color.png", 6f) { NormalMap = "textures/rock_normal.png", Tint = new Color(225, 220, 212) },
            new TerrainLayer("textures/ground_color.png", 3f) { NormalMap = "textures/ground_normal.png" }, // dirt by the stream
            new TerrainLayer { Tint = new Color(235, 238, 242) },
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

    /// <summary>The huts' shared meshes and materials (ambientCG bricks, planks and roofing tiles; CREDITS.md).</summary>
    private sealed record HutLook(Mesh Walls, Mesh Door, Mesh Roof, Mesh Gables, Material Wall, Material Wood, Material Tiles)
    {
        public static HutLook Create(Meshes meshes, ShowcaseAssets looks) => new(
            ShowcaseAssets.Box(meshes, new Vector3(5f, 2.8f, 4f), 1.6f),
            ShowcaseAssets.Box(meshes, new Vector3(1.1f, 2f, 0.1f), 1.1f),
            RoofMesh(meshes, new Vector3(5.8f, 1.8f, 4.8f), 2f, gables: false),
            RoofMesh(meshes, new Vector3(5.8f, 1.8f, 4.8f), 1.6f, gables: true),
            ShowcaseAssets.Material(looks.Bricks, new Color(235, 225, 215)),
            ShowcaseAssets.Material(looks.Planks, new Color(200, 170, 140)),
            ShowcaseAssets.Material(looks.Roof, new Color(220, 200, 190)));
    }

    private static void Hut(App app, Meshes meshes, HutLook look, ShowcaseAssets looks, Vector3 at, float yaw)
    {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        var hut = app.World.CreateEntity(new Transform3D(at, rotation), new Name("Hut"));
        Child(app, hut, look.Walls, look.Wall, new Vector3(0, 1.4f, 0), Vector3.One);
        Child(app, hut, look.Door, look.Wood, new Vector3(0, 1f, 2.03f), Vector3.One);
        Child(app, hut, look.Roof, look.Tiles, new Vector3(0, 2.8f, 0), Vector3.One);
        Child(app, hut, look.Gables, look.Wood, new Vector3(0, 2.8f, 0), Vector3.One);
        // A standing lantern by the door (Poly Haven's wooden lantern) with a glowing wick and a warm point light, which
        // carries the night; two barrels against the wall.
        var lantern = app.World.CreateEntity(new Transform3D(new Vector3(1.1f, 0f, 2.45f), null, new Vector3(2f)), new ModelRenderer(looks.Lantern), new Name("Lantern"));
        hut.AddChild(lantern);
        var lamp = new Material(new Color(255, 214, 150)) { EmissiveColor = new Color(255, 170, 80), EmissiveIntensity = 6f, Roughness = 0.2f };
        Child(app, hut, meshes.Sphere(0.06f, 6, 8), lamp, new Vector3(1.1f, 0.36f, 2.45f), Vector3.One);
        var light = app.World.CreateEntity(new Transform3D(new Vector3(1.1f, 0.5f, 2.75f)), new PointLight(new Color(255, 170, 90), 1.6f, 9f), new Name("Lantern light"));
        hut.AddChild(light);
        for (var k = 0; k < 2; k++)
        {
            var barrel = app.World.CreateEntity(new Transform3D(new Vector3(-1.6f - k * 0.75f, 0f, 2.45f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, k * 1.3f)),
                new ModelRenderer(looks.Barrel), new Name("Barrel"));
            hut.AddChild(barrel);
        }
    }

    private static void Child(App app, Entity parent, Mesh mesh, Material material, Vector3 position, Vector3 scale)
    {
        var e = app.World.CreateEntity(new Transform3D(position, null, scale), new MeshRenderer(mesh, material));
        parent.AddChild(e);
    }

    /// <summary>
    /// A roof of <paramref name="size"/> (its base at y = 0): the two slopes, or (<paramref name="gables"/>) the two
    /// triangular ends, with UVs repeating every <paramref name="metersPerRepeat"/> meters.
    /// </summary>
    private static Mesh RoofMesh(Meshes meshes, Vector3 size, float metersPerRepeat, bool gables)
    {
        float w = size.X * 0.5f, h = size.Y, d = size.Z * 0.5f;
        Vector3 l0 = new(-w, 0, -d), r0 = new(w, 0, -d), t0 = new(0, h, -d);
        Vector3 l1 = new(-w, 0, d), r1 = new(w, 0, d), t1 = new(0, h, d);
        var slope = MathF.Sqrt(w * w + h * h) / metersPerRepeat;
        var depth = size.Z / metersPerRepeat;
        if (!gables)
        {
            var left = Vector3.Normalize(new Vector3(-h, w, 0));
            var right = Vector3.Normalize(new Vector3(h, w, 0));
            Vector3[] p = [l0, t0, t1, l1, r0, r1, t1, t0];
            Vector3[] n = [left, left, left, left, right, right, right, right];
            Vector2[] uv = [new(0, slope), new(0, 0), new(depth, 0), new(depth, slope), new(0, slope), new(depth, slope), new(depth, 0), new(0, 0)];
            return meshes.Create(p, n, uv, [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6]);
        }
        var across = size.X / metersPerRepeat;
        var up = h / metersPerRepeat;
        Vector3[] gp = [l0, r0, t0, l1, t1, r1];
        Vector3[] gn = [-Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        Vector2[] guv = [new(0, up), new(across, up), new(across * 0.5f, 0), new(0, up), new(across * 0.5f, 0), new(across, up)];
        return meshes.Create(gp, gn, guv, [0, 2, 1, 3, 5, 4]);
    }

    /// <summary>The campfire: Poly Haven's stone fire pit, glowing coals and a flickering light that casts shadows (the flames, embers and smoke are GPU particles: <see cref="Effects"/>).</summary>
    private static void Campfire(App app, Meshes meshes, ShowcaseAssets looks, Vector3 at)
    {
        var fire = app.World.CreateEntity(new Transform3D(at), new Name("Campfire"));
        fire.AddChild(app.World.CreateEntity(new Transform3D(new Vector3(0, -0.05f, 0)), new ModelRenderer(looks.FirePit), new Name("Fire pit")));
        var coals = new Material(new Color(255, 120, 40)) { EmissiveColor = new Color(255, 110, 30), EmissiveIntensity = 3f };
        Child(app, fire, meshes.Sphere(0.22f, 8, 10), coals, new Vector3(0, 0.05f, 0), new Vector3(1f, 0.4f, 1f));
        var light = app.World.CreateEntity(new Transform3D(new Vector3(0, 0.8f, 0)), new PointLight(new Color(255, 140, 60), 2.2f, 12f) { CastShadows = true },
            new Name("Fire light"));
        fire.AddChild(light);
    }

    /// <summary>Boulders along both banks of the stream (Poly Haven's rock), placed from a fixed seed.</summary>
    private static void Rocks(App app, ShowcaseAssets looks)
    {
        var random = new Random(31);
        for (var i = 0; i < 14; i++)
        {
            var z = -60f + i * 9f + random.NextSingle() * 4f;
            var side = i % 2 == 0 ? -1f : 1f;
            var x = -6f * MathF.Sin(z * 0.02f) + side * (4.6f + random.NextSingle() * 2.5f);
            var scale = 0.35f + random.NextSingle() * 0.5f;
            var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, random.NextSingle() * MathF.Tau);
            app.World.CreateEntity(new Transform3D(new Vector3(x, Height(x, z) - 0.25f * scale, z), yaw, new Vector3(scale)),
                new ModelRenderer(looks.Rock), new Name("Rock"));
        }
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
}
