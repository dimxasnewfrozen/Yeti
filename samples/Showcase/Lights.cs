using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Showcase;

/// <summary>The night lights the panel controls: the fireflies (how many are lit) and the campfire's embers.</summary>
internal sealed class LightShow
{
    public readonly List<Entity> Fireflies = [];
    public readonly List<Entity> Glows = [];
    public readonly List<Entity> Embers = [];
    public Vector3[] Homes = [];
    public float[] Phases = [];
    public Vector3 Fire;

    /// <summary>How many fireflies are lit (the panel's slider).</summary>
    public int Count;
}

/// <summary>
/// The valley's many small lights (M22 S5, clustered lighting): lanterns on posts along both banks of the stream, embers
/// rising from the campfire, and up to <see cref="MaxFireflies"/> fireflies drifting over the valley floor, each a real
/// point light. On SDL3 every lit surface takes the lights of its own cluster (<see cref="Lighting.Clustered"/>); with
/// clustered lighting off, or on OpenGL, each camera keeps only its strongest 8 point lights.
/// </summary>
internal static class Lights
{
    /// <summary>The fireflies created (the slider's top), the lanterns per bank, and the embers.</summary>
    public const int MaxFireflies = 1000, LanternsPerBank = 30, Embers = 40;

    public static void Add(App app, ShowcaseOptions options)
    {
        var show = app.Resources.Insert(new LightShow { Count = Math.Clamp(options.Fireflies, 0, MaxFireflies) });
        app.OnStartup(a =>
        {
            var lighting = a.Resources.Get<Lighting>();
            var clustered = lighting.Clustered;
            clustered.Mode = options.NoClustered ? ClusteredLightingMode.Off : ClusteredLightingMode.On;
            clustered.DebugHeatmap = options.Heatmap;
            lighting.Clustered = clustered;

            var meshes = a.Resources.Get<Meshes>();
            var world = a.World;
            Lanterns(world, meshes, a.Resources.Get<ShowcaseAssets>().Lantern);

            // Fireflies: a deterministic scatter over the valley floor around the village, 0.6..2.6 m above the ground.
            var glow = new Material(new Color(214, 255, 120)) { EmissiveColor = new Color(190, 255, 90), EmissiveIntensity = 6f };
            var dot = meshes.Sphere(0.05f, 4, 6);
            var random = new Random(5);
            show.Homes = new Vector3[MaxFireflies];
            show.Phases = new float[MaxFireflies];
            for (var i = 0; i < MaxFireflies; i++)
            {
                var x = Valley.Village.X - 30f + random.NextSingle() * 70f;
                var z = Valley.Village.Z - 50f + random.NextSingle() * 100f;
                var home = new Vector3(x, Valley.Height(x, z) + 0.6f + random.NextSingle() * 2f, z);
                show.Homes[i] = home;
                show.Phases[i] = random.NextSingle() * MathF.Tau;
                show.Fireflies.Add(world.CreateEntity(new Transform3D(home), new PointLight(new Color(190, 255, 100), 0.9f, 2.6f), new Name("Firefly")));
                show.Glows.Add(world.CreateEntity(new Transform3D(home), new MeshRenderer(dot, glow) { CastShadows = false }, new Name("Firefly glow")));
            }

            // Embers: small orange lights over the campfire.
            var fire = new Vector3(Valley.Village.X - 6f, 0, Valley.Village.Z + 4f);
            show.Fire = fire with { Y = Valley.Height(fire.X, fire.Z) };
            for (var i = 0; i < Embers; i++)
                show.Embers.Add(world.CreateEntity(new Transform3D(show.Fire), new PointLight(new Color(255, 120, 40), 0.7f, 1.8f), new Name("Ember")));
        });
        app.AddSystem(Phase.Update, new LightShowSystem(show));
    }

    /// <summary>Lanterns (Poly Haven's wooden lantern, with a glowing wick) on posts along both banks of the stream, every 8 m.</summary>
    private static void Lanterns(World world, Meshes meshes, Model lantern)
    {
        var post = new Material(new Color(70, 54, 40)) { Roughness = 0.8f };
        var lamp = new Material(new Color(255, 220, 160)) { EmissiveColor = new Color(255, 180, 90), EmissiveIntensity = 6f, Roughness = 0.2f };
        var ball = meshes.Sphere(0.05f, 6, 8);
        for (var i = 0; i < LanternsPerBank; i++)
        {
            var z = -110f + i * 8f;
            foreach (var side in (ReadOnlySpan<float>)[-1f, 1f])
            {
                var x = -6f * MathF.Sin(z * 0.02f) + side * 6.5f;
                var ground = Valley.Height(x, z);
                world.CreateEntity(new Transform3D(new Vector3(x, ground + 0.8f, z), null, new Vector3(0.1f, 1.6f, 0.1f)),
                    new MeshRenderer(meshes.Cube(), post), new Name("Lantern post"));
                world.CreateEntity(new Transform3D(new Vector3(x, ground + 1.6f, z), null, new Vector3(1.3f)), new ModelRenderer(lantern) { CastShadows = false },
                    new Name("Lantern"));
                world.CreateEntity(new Transform3D(new Vector3(x, ground + 1.83f, z)), new MeshRenderer(ball, lamp) { CastShadows = false }, new Name("Lantern wick"));
                world.CreateEntity(new Transform3D(new Vector3(x, ground + 1.83f, z)), new PointLight(new Color(255, 176, 96), 1.3f, 7f), new Name("Lantern light"));
            }
        }
    }
}

/// <summary>Drifts the fireflies and pulses them, lights only the first <see cref="LightShow.Count"/>, and flickers the embers.</summary>
internal sealed class LightShowSystem(LightShow show) : GameSystem
{
    protected override void OnUpdate()
    {
        var t = (float)App.Time.Elapsed;
        for (var i = 0; i < show.Fireflies.Count; i++)
        {
            var on = i < show.Count;
            var phase = show.Phases[i];
            var home = show.Homes[i];
            var p = home + new Vector3(MathF.Sin(t * 0.31f + phase) * 1.6f, MathF.Sin(t * 0.73f + phase * 2f) * 0.4f, MathF.Cos(t * 0.27f + phase) * 1.6f);
            var pulse = 0.35f + 0.65f * MathF.Max(0f, MathF.Sin(t * 1.7f + phase * 3f));
            show.Fireflies[i].Get<Transform3D>().Position = p;
            show.Fireflies[i].Get<PointLight>().Intensity = on ? 0.9f * pulse : 0f;
            show.Glows[i].Get<Transform3D>().Position = on ? p : p with { Y = -100f };
        }
        for (var i = 0; i < show.Embers.Count; i++)
        {
            // Each ember rises 2.5 m over its own 2..3.5 s life, swirling, and fades as it climbs.
            var life = 2f + (i % 7) * 0.25f;
            var age = (t + i * 0.37f) % life / life;
            var a = i * 2.4f + t * (0.6f + (i % 3) * 0.2f);
            var r = 0.2f + age * (0.4f + (i % 5) * 0.1f);
            show.Embers[i].Get<Transform3D>().Position = show.Fire + new Vector3(MathF.Cos(a) * r, 0.4f + age * 2.5f, MathF.Sin(a) * r);
            show.Embers[i].Get<PointLight>().Intensity = 0.8f * (1f - age) * (0.7f + 0.3f * MathF.Sin(t * 13f + i));
        }
    }
}
