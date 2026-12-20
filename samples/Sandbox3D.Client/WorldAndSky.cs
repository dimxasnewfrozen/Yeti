using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Streaming;
using Yeti.Transforms;

/// <summary>
/// M18 world-scale features, each behind a flag so the default sandbox is unchanged:
/// <list type="bullet">
/// <item><c>--sky</c>: a procedural sky behind the main camera, and a day cycle (assets/daycycle.data.json) driving the sun,
/// ambient light, fog and sky. The clock is this sample's: one game hour per 20 s, T to speed it up 30 times;
/// <c>--hour H</c> picks the start (default 16.5).</item>
/// <item><c>--ssao</c>: screen-space ambient occlusion on the main camera.</item>
/// <item><c>--decals</c>: a shot ball that hits something static leaves a scorch mark (pooled decals, 20 s each).</item>
/// <item><c>--stream</c>: a ring of streamed cells around the hero (Sandbox3D.Shared's streaming world); the HUD counts them.</item>
/// <item><c>--ssao-full</c>, <c>--ssao-samples N</c> (hidden, for measuring with <c>--bench</c>): full-resolution SSAO, another sample count.</item>
/// </list>
/// </summary>
internal static class WorldAndSky
{
    public static void Add(App app, string[] args)
    {
        var sky = args.Contains("--sky");
        var ssao = args.Contains("--ssao");
        var decals = args.Contains("--decals");
        var stream = args.Contains("--stream");
        var hourAt = Array.IndexOf(args, "--hour");
        var hour = hourAt >= 0 && hourAt + 1 < args.Length ? float.Parse(args[hourAt + 1], CultureInfo.InvariantCulture) : 16.5f;
        var fast = app.Resources.Get<InputActions>().Button("fast-time").Bind(Key.T);

        app.OnStartup(a =>
        {
            var camera = MainCamera(a.World);
            if (sky && camera.IsAlive)
            {
                camera.Add(new Sky { SunSize = 2.5f, SunGlow = 0.5f });
                var data = a.Resources.Get<DataAssets>();
                var profile = default(DataAsset<DayCycleProfile>);
                try
                {
                    profile = data.LoadNow<DayCycleProfile>("daycycle.data.json");
                }
                catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
                {
                    a.Log.LogWarning("Day cycle asset: {Message}; using the default day", e.Message);
                }
                a.World.CreateEntity(new TimeOfDay(hour) { Profile = profile });
                var lighting = a.Resources.Get<Lighting>();
                lighting.Fog = new Fog(Color.White, 40f, 110f); // its colour follows the sky's horizon
            }
            if (ssao && camera.IsAlive)
            {
                ref var post = ref camera.Get<PostProcess>();
                // --ssao-full and --ssao-samples N (hidden, for measuring): full resolution, another sample count.
                var samplesAt = Array.IndexOf(args, "--ssao-samples");
                post.AmbientOcclusion = new AmbientOcclusion
                {
                    Enabled = true,
                    Method = AmbientOcclusionMethod.Ssao,
                    Radius = 0.8f,
                    Intensity = 1.5f,
                    HalfResolution = !args.Contains("--ssao-full"),
                    Blur = true,
                    BlurSharpness = 40f,
                    Samples = samplesAt >= 0 && samplesAt + 1 < args.Length ? int.Parse(args[samplesAt + 1], CultureInfo.InvariantCulture) : 16,
                    Bias = 0.025f,
                };
            }
            if (decals)
            {
                var scorch = a.Resources.Get<Textures>().Create(64, 64, ScorchPixels(64));
                var pool = a.Resources.Get<Decals>();
                a.AddSystem(Phase.FixedUpdate, new ScorchSystem(pool, scorch, a.Resources.Get<CollisionEvents3D>(), a.Resources.Get<PhysicsWorld3D>()));
                // A few marks from "earlier shots" (pooled, kept until recycled), and one placed decal: an entity with a
                // Decal, projected down its local -Y over a 3 x 3 m box, which scenes can save.
                var random = new Random(3);
                for (var i = 0; i < 6; i++)
                {
                    var at = new Vector3(3f + (i % 2) * 1.1f, 0f, -2.6f + i * 1f); // the open ground between the pyramid and the goal
                    pool.Spawn(new DecalSpawn(at, Vector3.UnitY, scorch) { Size = new Vector2(0.9f + random.NextSingle() * 0.6f), Rotation = random.NextSingle() * MathF.Tau });
                }
                a.World.CreateEntity(new Transform3D(new Vector3(-1.5f, 0f, -4.5f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f), new Vector3(3f, 1f, 3f)),
                    new Decal(scorch) { Tint = new Color(255, 120, 40) });
            }
        });
        if (sky) app.AddSystem(Phase.Update, new ClockSystem(fast));
        if (sky || stream) app.AddSystem(Phase.RenderUI, new WorldHudSystem(app.Resources.Get<Draw>(), app.Resources.Get<Window>()));
    }

    /// <summary>The window camera with the orbit controls.</summary>
    private static Entity MainCamera(World world)
    {
        foreach (var chunk in world.Query<Camera3D, OrbitCamera>().Chunks)
            if (chunk.Length > 0) return chunk.Entities[0];
        return default;
    }

    /// <summary>A soft, blotchy black-brown disc with a ragged edge.</summary>
    private static Color[] ScorchPixels(int size)
    {
        var pixels = new Color[size * size];
        var random = new Random(7);
        var bumps = new float[16];
        for (var i = 0; i < bumps.Length; i++) bumps[i] = 0.8f + random.NextSingle() * 0.25f;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var d = new Vector2(x + 0.5f, y + 0.5f) / size * 2f - Vector2.One;
                var angle = MathF.Atan2(d.Y, d.X) / MathF.Tau + 0.5f;
                var k = angle * bumps.Length;
                var i0 = (int)k % bumps.Length;
                var edge = bumps[i0] + (bumps[(i0 + 1) % bumps.Length] - bumps[i0]) * (k - MathF.Floor(k));
                var r = d.Length() / edge;
                var alpha = Math.Clamp((1f - r) * 3f, 0f, 1f) * (0.75f + random.NextSingle() * 0.25f);
                var shade = (byte)(18 + 30 * MathF.Min(r, 1f));
                pixels[y * size + x] = new Color(shade, (byte)(shade * 0.8f), (byte)(shade * 0.6f), (byte)(alpha * 255));
            }
        return pixels;
    }
}

/// <summary>The sample's own day cycle: a game hour per 20 s, 30 times faster while T is held. The engine only shows the value.</summary>
internal sealed class ClockSystem(InputAction fast) : QuerySystem<TimeOfDay>
{
    protected override void OnUpdate()
    {
        var hoursPerSecond = (fast.IsDown ? 30f : 1f) / 20f;
        foreach (var chunk in Query.Chunks)
            foreach (ref var clock in chunk.Span1)
                clock.Hours = (clock.Hours + Delta * hoursPerSecond) % 24f;
    }
}

/// <summary>A ball that hits a static body fast leaves a scorch decal there, facing the ball, at a random angle.</summary>
internal sealed class ScorchSystem(Decals decals, Texture scorch, CollisionEvents3D events, PhysicsWorld3D physics) : GameSystem
{
    private const float BallRadius = 0.3f;
    private readonly Random _random = new(11);

    protected override void OnUpdate()
    {
        foreach (ref readonly var contact in events.Begin)
        {
            if (IsBall(contact.A) && IsStatic(contact.B)) Scorch(contact.A, contact.Normal);
            else if (IsBall(contact.B) && IsStatic(contact.A)) Scorch(contact.B, -contact.Normal);
        }
    }

    private static bool IsBall(Entity e) => e.IsAlive && e.TryGet<RigidBody3D>(out var body) && body.Bullet;

    private static bool IsStatic(Entity e) => e.IsAlive && e.TryGet<RigidBody3D>(out var body) && body.Type == BodyType3D.Static;

    private void Scorch(Entity ball, Vector3 towardsSurface)
    {
        if (physics.GetVelocity(ball).Length() < 3f) return;
        var at = ball.Get<Transform3D>().Position + towardsSurface * BallRadius;
        var size = 0.9f + _random.NextSingle() * 0.5f;
        decals.Spawn(new DecalSpawn(at, -towardsSurface, scorch)
        {
            Size = new Vector2(size),
            Depth = 0.6f,
            Rotation = _random.NextSingle() * MathF.Tau,
            Lifetime = 20f,
            FadeOut = 4f,
        });
    }
}

/// <summary>Top-right, under the goal counter: the time of day (--sky) and the streamed cells (--stream).</summary>
internal sealed class WorldHudSystem(Draw draw, Window window) : GameSystem
{
    private string _text = "";
    private int _shownMinutes = -1, _shownLoaded = -1, _shownPending = -1;
    private Query<TimeOfDay> _clocks = null!;

    protected override void OnAttach() => _clocks = World.Query<TimeOfDay>();

    protected override void OnUpdate()
    {
        var minutes = -1;
        foreach (var chunk in _clocks.Chunks)
            if (chunk.Length > 0) minutes = (int)(chunk.Span1[0].Hours * 60f);
        Resources.TryGet<WorldStreamer>(out var streamer);
        var loaded = streamer?.LoadedCount ?? -1;
        var pending = streamer?.PendingCount ?? -1;
        if (minutes != _shownMinutes || loaded != _shownLoaded || pending != _shownPending)
        {
            (_shownMinutes, _shownLoaded, _shownPending) = (minutes, loaded, pending);
            var time = minutes >= 0 ? $"{minutes / 60:00}:{minutes % 60:00} (hold T: fast)   " : "";
            var cells = streamer != null ? $"cells {loaded}/{streamer.CellCount} (+{pending} loading)" : "";
            _text = time + cells;
        }
        // Under the goal counter, top-right (the F1 overlay owns the top-left).
        var k = window.ContentScale;
        var width = draw.MeasureText(_text, 22 * k).X;
        var at = new Vector2(window.Width - width - 36 * k, 64 * k);
        draw.Screen.Rect(at, new Vector2(width + 24 * k, 34 * k), Color.Black.WithAlpha((byte)150));
        draw.Screen.Text(_text, at + new Vector2(12 * k, 6 * k), 22 * k, Color.OffWhite);
    }
}
