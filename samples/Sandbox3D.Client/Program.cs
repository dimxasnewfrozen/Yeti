using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Sandbox3D;
using Yeti;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Transforms;

// --device-selftest (hidden, for checks): after startup, the engine renders a test image with its GPU device, reads it
// back, logs "Device self-test ... PASS" (or FAIL, exit code 1) and exits (the engine's YETI_DEBUG_DEVICE_SELFTEST switch).
if (args.Contains("--device-selftest")) Environment.SetEnvironmentVariable("YETI_DEBUG_DEVICE_SELFTEST", "1");

// YETI_DEBUG_BACKEND=sdl3 (hidden, temporary for M20 G1 checks): run on the SDL3 backend. E1 replaces it with --backend.
var backend = Environment.GetEnvironmentVariable("YETI_DEBUG_BACKEND") == "sdl3" ? Yeti.Backend.Sdl3.Sdl3Backend.Create() : null;

var app = new App(new AppConfig { Name = "Sandbox3D" })
    // --maximized (hidden, for checks): open the window maximized. --window WxH: that many pixels.
    .AddPlugin(new ClientPlugin(Yeti.Samples.WindowArgs.Apply(new WindowConfig { Width = 1280, Height = 720, Maximized = args.Contains("--maximized"), Backend = backend }, args)))
#if DEBUG
    // F2: edit mode; --editor starts in it. F1: the stats overlay, shown from the start with --profiler (its summary is there).
    .AddPlugin(new Yeti.Editor.EditorPlugin(new Yeti.Editor.EditorConfig { Overlay = new Yeti.Editor.DebugOverlayConfig { StartVisible = args.Contains("--profiler") } }))
    // Editor self-checks, only with an --editor-*test flag.
    .AddPlugin<Yeti.Editor.Checks.EditorChecksPlugin>()
    // M18 phase C: Window > Dialogue; --dialogue-panel opens it on the demo's conversation.
    .AddPlugin(new Yeti.Dialogue.Editor.DialogueEditorPlugin(open: args.Contains("--dialogue-panel"), asset: args.Contains("--dialogue-panel") ? DialogueDemo.AssetPath : null))
#endif
    // --prebaked-navmesh: load assets/sandbox.navmesh instead of baking at startup (M17).
    // --terrain: the terrain around the sandbox (M18); --hero-terrain also runs the hero up a hill on it.
    // --stream (M18): a ring of streamed cells around the hero.
    .AddPlugin(new SandboxPlugin
    {
        PrebakedNavMesh = args.Contains("--prebaked-navmesh"),
        Terrain = args.Contains("--terrain") || args.Contains("--hero-terrain"),
        Stream = args.Contains("--stream"),
    });

var window = app.Resources.Get<Window>();
var draw = app.Resources.Get<Draw>();
var devices = app.Resources.Get<InputDevices>();
var actions = app.Resources.Get<InputActions>();
var pan = actions.Vector2("pan").BindKeys(Key.A, Key.D, Key.W, Key.S).BindKeys(Key.Left, Key.Right, Key.Up, Key.Down);
var shoot = actions.Button("shoot").Bind(MouseButton.Left);
var sky = new Color(178, 200, 222);
var minimap = default(RenderTarget);

app.OnStartup(a =>
{
    var lighting = a.Resources.Get<Lighting>();
    lighting.Ambient = new AmbientLight(new Color(190, 205, 235), 0.35f);
    lighting.Fog = new Fog(sky, 30f, 80f);

    // The main camera: bloom on the bright highlights, ACES tone mapping and a light vignette (F6 toggles them).
    var post = new PostProcess
    {
        Bloom = new Bloom { Enabled = true, Threshold = 0.9f, Intensity = 0.5f, Radius = 1.2f },
        ToneMapping = new ToneMapping { Mode = ToneMapper.Aces, Exposure = 1.1f },
        ColorGrading = new ColorGrading { Enabled = true, Saturation = 1.1f, Vignette = 0.25f },
    };
    // The game's own cameras and lights are Persistent: the editor keeps them when it opens another scene.
    // --orbit yaw,pitch,distance,x,y,z (hidden, for screenshots): where the orbit camera starts.
    var orbit = new OrbitCamera(new Vector3(2, 1.5f, 0), 0.6f, 0.45f, 20f);
    var orbitAt = Array.IndexOf(args, "--orbit");
    if (orbitAt >= 0 && orbitAt + 1 < args.Length)
    {
        var o = args[orbitAt + 1].Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        orbit = new OrbitCamera(new Vector3(o[3], o[4], o[5]), o[0], o[1], o[2]);
    }
    a.World.CreateEntity(new Transform3D(), new Camera3D { ClearColor = sky }, post, orbit).AddTag<Persistent>();
    // The sun shines down its local -Z: pitched 50° down, from the left of the starting view, so the shadows it
    // casts (F7 toggles them) fall into view.
    a.World.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.CreateFromYawPitchRoll(-1.2f, -0.9f, 0)), new DirectionalLight(new Color(255, 244, 225), 0.9f, castShadows: true)).AddTag<Persistent>();
    // Four cascades of 1024 px (the memory of one 2048 map) over 60 m: sharp up close, still shadowed far away. F10 tints them.
    lighting.Shadows = new ShadowSettings { Distance = 60f, Cascades = 4, Resolution = 1024 };

    // A minimap: an overhead orthographic camera draws into a render target, shown bottom-right by the HUD. The target
    // is an asset (M16), so a scene saving this camera keeps it by path: assets/minimap.rendertarget.data.json.
    var targets = a.Resources.Get<RenderTargets>();
    try
    {
        minimap = targets.Load("minimap.rendertarget.data.json");
    }
    catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
    {
        a.Log.LogWarning("Minimap target asset: {Message}; using a code-made one", e.Message);
        minimap = targets.Create(220, 220);
    }
    a.World.CreateEntity(new Transform3D(new Vector3(0, 40, 0), Quaternion.CreateFromYawPitchRoll(0, -MathF.PI / 2, 0)),
        new Camera3D { Projection = ProjectionMode.Orthographic, OrthoSize = 34f, ClearColor = new Color(30, 34, 40), Target = minimap }).AddTag<Persistent>();
    // The warm point light casts shadows in every direction (Lighting.MaxShadowedPointLights, 1 by default).
    a.World.CreateEntity(new Transform3D(new Vector3(-5, 3, 5)), new PointLight(new Color(255, 170, 90), 1.6f, 12f, castShadows: true)).AddTag<Persistent>();
    a.World.CreateEntity(new Transform3D(SandboxPlugin.GoalCenter + new Vector3(0, 2.5f, 0)), new PointLight(new Color(90, 255, 140), 1f, 8f)).AddTag<Persistent>();
#if DEBUG
    // The editor (F2, --editor) opens with the top box of the pyramid selected.
    var (top, topY) = (default(Entity), float.MinValue);
    a.World.Query<Transform3D, Collider3D>().ForEach((ref Transform3D t, ref Collider3D c, Entity e) =>
    {
        if (c.Shape == Shape3D.Box && e.Has<Prop>() && t.Position.Y > topY) (top, topY) = (e, t.Position.Y);
    });
    a.Resources.Get<Yeti.Editor.EditorState>().Selected = top;
#endif
});

Effects3D.Add(app); // M9: impact sparks, goal fountain, animated robot (Effects3D.cs)
CustomRendering.Add(app); // M11: toon surface shader, spot light, custom renderable (CustomRendering.cs)
ShadowsAndInstancing.Add(app, args); // M16: cascades, spot/point shadows, 5,000 instanced field blocks (ShadowsAndInstancing.cs)
Crowd.Add(app, args); // M16: a crowd of GPU-skinned robots, G toggles it, K switches GPU/CPU skinning (Crowd.cs)
Characters.Add(app, args); // M17: the hero, the walking robots, IK, the follow camera and click-to-walk (Characters.cs)
RagdollDemo.Add(app, args); // M18: --ragdoll, F shoots the hero into a ragdoll and gets it up again (Ragdoll.cs)
Forest.Add(app, args); // M18: --forest, a few thousand scattered trees and rocks with LOD, impostors and cutout leaves (Forest.cs)
WorldAndSky.Add(app, args); // M18: --sky (and the day cycle), --ssao, --decals, --stream (WorldAndSky.cs)
UiDemo.Add(app, args); // M18: --ui-demo, nameplates, floating damage numbers, an inventory grid and a locale toggle (UiDemo.cs)
AiDemo.Add(app, args); // M18 phase C: --ai-demo, guards with a behaviour tree, perception and MoveTo (AiDemo.cs)
DialogueDemo.Add(app, args); // M18 phase C: --dialogue-demo, talk to a robot (E) for a short quest conversation (DialogueDemo.cs)
CamFx.Add(app, args); // M18 phase B: --cam-rig (B: top-down), --trails, --ambience, --profiler (CamFx.cs)
app.AddSystem(Phase.Update, new AttachVisualsSystem(app.Resources.Get<Meshes>(), hideGround: args.Contains("--terrain") || args.Contains("--hero-terrain")));
app.AddSystem(Phase.Update, new OrbitCameraSystem(devices, pan, app.Resources.Get<CharacterView>()), SystemOrder.Late);
// Shots: aimed in Update (the cursor is a raw device), fired in the fixed step, so the ball enters the simulation on a tick.
// Ctrl+click aims a walk order instead (M17).
var shots = new ShotQueue();
app.AddSystem(Phase.Update, new AimSystem(shoot, devices, app.Resources.Get<Cameras>(), shots, app.Resources.Get<PhysicsWorld3D>(), app.Resources.Get<WalkOrders>()));
app.AddSystem(Phase.FixedUpdate, new FireSystem(shots, app.Resources.Get<Scenes>(), app.Resources.Get<Prefabs>(), app.Resources.Get<PhysicsWorld3D>()));
app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
{
    // World-space debug drawing is recorded in Update (D-019).
    draw.Grid(30, 1f);
    draw.BoxWire(SandboxPlugin.GoalCenter, SandboxPlugin.GoalSize, new Color(40, 200, 90));
}));
app.AddSystem(Phase.Update, new ToggleSystem(devices, app.Resources.Get<Lighting>()));
// --full-help (hidden, for screenshots): start with every control shown, as H does.
app.AddSystem(Phase.RenderUI, new HudSystem(app.Resources.Get<GoalCount>(), draw, window, app.Resources.Get<RenderTargets>(), () => minimap) { Full = args.Contains("--full-help") });

// --smoke <seconds>: save sandbox3d-smoke.png and exit (CI / quick checks).
var smokeAt = Array.IndexOf(args, "--smoke");
if (smokeAt >= 0 && smokeAt + 1 < args.Length)
{
    var after = double.Parse(args[smokeAt + 1], CultureInfo.InvariantCulture);
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.RealElapsed < after) return;
        window.Screenshot("sandbox3d-smoke.png");
        app.RequestExit();
    }));
}

// --smoke-frames N: a golden screenshot, sandbox3d-smoke.png at frame N with a fixed frame time (samples/Shared/SmokeFrames.cs).
Yeti.Samples.SmokeFrames.Add(app, args, "sandbox3d-smoke.png");

// --save-load-test (hidden): spawns a ball, then does what F5 and F9 do, at fixed ticks 60 and 61; logs the counts and exits at tick 90.
if (args.Contains("--save-load-test"))
{
    var scenes = app.Resources.Get<Scenes>();
    var commands = app.World.CreateCommandBuffer();
    var props = app.World.Query<Prop>();
    var rendered = app.World.Query<Prop, MeshRenderer>();
    var step = 0;
    app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
    {
        var tick = app.Time.FixedTick;
        if (step == 0 && tick >= 60)
        {
            step = 1;
            scenes.Spawn(app.Resources.Get<Prefabs>().Ball, app.World).Teleport(new Transform3D(new Vector3(0, 10, 0))); // as a shot would
            var saved = SaveLoadSystem.Save(app.World, scenes);
            app.Log.LogInformation("save-load-test: tick {Tick} saved {Saved} props ({Rendered} with MeshRenderer) to {Path}",
                tick, saved, rendered.Count, SandboxPlugin.SavePath);
        }
        else if (step == 1 && tick >= 61)
        {
            step = 2;
            SaveLoadSystem.Load(app.World, scenes, commands);
            app.Log.LogInformation("save-load-test: tick {Tick} loaded: {Props} props, {Rendered} with MeshRenderer, {Interp} interpolated, {Bullets} bullets",
                tick, props.Count, rendered.Count, app.World.Query<Prop, PreviousTransform3D>().Count, CountBullets(app.World));
        }
        else if (step == 2 && tick >= 90)
        {
            app.Log.LogInformation("save-load-test: tick {Tick} {Props} props, {Awake} awake bodies",
                tick, props.Count, app.Resources.Get<PhysicsWorld3D>().AwakeBodyCount);
            app.RequestExit();
        }
    }));
}

app.Run();

static int CountBullets(World world)
{
    var n = 0;
    foreach (var chunk in world.Query<RigidBody3D, Prop>().Chunks)
        for (var i = 0; i < chunk.Length; i++)
            if (chunk.Span1[i].Bullet) n++;
    return n;
}

/// <summary>Orbits <see cref="Target"/>: the goal values follow input, the current ones ease towards them.</summary>
internal struct OrbitCamera(Vector3 target, float yaw, float pitch, float distance) : IComponent
{
    public Vector3 Target = target, GoalTarget = target;
    public float Yaw = yaw, GoalYaw = yaw;
    /// <summary>Elevation above the horizon in radians.</summary>
    public float Pitch = pitch, GoalPitch = pitch;
    public float Distance = distance, GoalDistance = distance;
}

internal struct HasVisuals : ITag;

/// <summary>
/// Gives every collider entity a mesh once: props in palette colors, a gray ground, a see-through goal zone. With
/// <paramref name="hideGround"/> (the terrain is on), the ground box keeps its collider but isn't drawn: the terrain's
/// clearing, level with its top, is the ground you see.
/// </summary>
internal sealed class AttachVisualsSystem(Meshes meshes, bool hideGround = false) : GameSystem
{
    private static readonly Color[] Palette =
        [new(231, 76, 60), new(241, 196, 15), new(52, 152, 219), new(155, 89, 182), new(236, 240, 241)];
    private Query<Transform3D, Collider3D> _new = null!;
    private CommandBuffer _commands = null!;

    protected override void OnAttach()
    {
        _new = World.Query<Transform3D, Collider3D>().WithoutTag<HasVisuals>();
        _commands = World.CreateCommandBuffer();
    }

    protected override void OnUpdate()
    {
        foreach (var chunk in _new.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref var c = ref chunk.Span2[i];
                if (hideGround && entity.HasTag<SandboxGround>())
                {
                    _commands.AddTag<HasVisuals>(entity.Id);
                    continue;
                }
                var material = entity.TryGet<Prop>(out var prop) ? new Material(Palette[prop.Palette % Palette.Length])
                    : entity.Has<MovingPlatform>() ? new Material(new Color(230, 150, 60))
                    : c.IsTrigger ? new Material(new Color(40, 200, 90, 50)) { Unlit = true }
                    : new Material(new Color(96, 104, 112));
                Mesh mesh;
                switch (c.Shape)
                {
                    case Shape3D.Box: // a unit cube scaled to the box (physics ignores scale)
                        mesh = meshes.Cube(1f);
                        entity.Teleport(chunk.Span1[i] with { Scale = c.Size });
                        break;
                    case Shape3D.Sphere: mesh = meshes.Sphere(c.Radius, 20, 20); break;
                    default: mesh = meshes.Capsule(c.Radius, c.Height); break;
                }
                _commands.Add(entity.Id, new MeshRenderer(mesh, material));
                _commands.AddTag<HasVisuals>(entity.Id);
            }
        _commands.Playback();
    }
}

/// <summary>
/// Right-drag orbits, the wheel zooms, WASD/arrows pan the target; everything eases in. In follow mode (V, M17) the
/// target is the hero instead, a few meters away, and WASD drives the hero (Characters.cs).
/// </summary>
internal sealed class OrbitCameraSystem(InputDevices devices, InputAction pan, CharacterView view) : QuerySystem<Transform3D, OrbitCamera>
{
    private bool _following;
    private Vector3 _savedTarget;
    private float _savedDistance;

    protected override void OnUpdate()
    {
        var mouse = devices.Mouse;
        var free = !devices.MouseCapturedByUI;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var o = ref chunk.Span2[i];
                var follow = view.Follow && view.Hero.IsAlive;
                if (follow != _following)
                {
                    // Switching: remember the free camera's target and distance, and come back to them.
                    _following = follow;
                    if (follow) (_savedTarget, _savedDistance, o.GoalDistance) = (o.GoalTarget, o.GoalDistance, 7f);
                    else (o.GoalTarget, o.GoalDistance) = (_savedTarget, _savedDistance);
                }
                if (free && devices.IsMouseDown(MouseButton.Right))
                {
                    o.GoalYaw -= mouse.Delta.X * 0.006f;
                    o.GoalPitch = Math.Clamp(o.GoalPitch + mouse.Delta.Y * 0.006f, 0.05f, 1.5f);
                }
                if (free && mouse.Wheel != 0)
                    o.GoalDistance = Math.Clamp(o.GoalDistance * MathF.Pow(0.88f, mouse.Wheel), 4f, 60f);

                // Pan on the ground plane, relative to where the camera faces (pan is y-down: W gives -1).
                var forward = new Vector3(-MathF.Sin(o.Yaw), 0, -MathF.Cos(o.Yaw));
                var right = new Vector3(MathF.Cos(o.Yaw), 0, -MathF.Sin(o.Yaw));
                if (follow) o.GoalTarget = view.HeroRenderPosition(App.Time) + new Vector3(0, 1.4f, 0);
                else o.GoalTarget += (right * pan.Vector.X - forward * pan.Vector.Y) * (0.8f * o.GoalDistance * Delta);

                var ease = 1f - MathF.Exp(-12f * Delta);
                o.Target = follow ? Vector3.Lerp(o.Target, o.GoalTarget, 1f - MathF.Exp(-20f * Delta)) : Vector3.Lerp(o.Target, o.GoalTarget, ease);
                o.Yaw += (o.GoalYaw - o.Yaw) * ease;
                o.Pitch += (o.GoalPitch - o.Pitch) * ease;
                o.Distance += (o.GoalDistance - o.Distance) * ease;

                // The camera looks down its local -Z, so sit at +Z of the rotated frame.
                var rotation = Quaternion.CreateFromYawPitchRoll(o.Yaw, -o.Pitch, 0);
                ref var t = ref chunk.Span1[i];
                t.Rotation = rotation;
                t.Position = o.Target + Vector3.Transform(new Vector3(0, 0, o.Distance), rotation);
            }
    }
}

/// <summary>Shots aimed this frame and not fired yet: rays from the camera through the cursor.</summary>
internal sealed class ShotQueue
{
    public readonly List<(Vector3 Origin, Vector3 Direction)> Pending = [];
}

/// <summary>
/// Left click aims a shot from the camera through the cursor; <see cref="FireSystem"/> fires it on the next tick.
/// Ctrl+click instead finds the ground under the cursor and queues a walk order for the walkers near it (M17).
/// </summary>
internal sealed class AimSystem(InputAction shoot, InputDevices devices, Cameras cameras, ShotQueue shots, PhysicsWorld3D physics, WalkOrders orders) : GameSystem
{
    protected override void OnUpdate()
    {
        if (!shoot.WasPressed || !cameras.Has3D) return;
        var ray = cameras.ScreenRay(devices.Mouse.Position);
        if (!devices.IsKeyDown(Key.LeftControl) && !devices.IsKeyDown(Key.RightControl))
        {
            shots.Pending.Add(ray);
            return;
        }
        // Skip the characters' capsules; only fairly flat surfaces count as somewhere to walk.
        if (physics.Raycast(ray.Origin, ray.Direction, 200f, ~SandboxPlugin.CharacterCategory, out var hit) && hit.Normal.Y > 0.6f)
        {
            orders.Pending.Add(hit.Point);
            (orders.Last, orders.LastTime) = (hit.Point, App.Time.RealElapsed);
        }
    }
}

/// <summary>In the fixed step: fires each aimed shot, a heavy ball (a copy of assets/ball.scene.json).</summary>
internal sealed class FireSystem(ShotQueue shots, Scenes scenes, Prefabs prefabs, PhysicsWorld3D physics) : GameSystem
{
    private const float Speed = 30f;

    protected override void OnUpdate()
    {
        foreach (var (origin, direction) in shots.Pending)
        {
            // The prefab has the mesh, material, collider and a bullet body (continuous collision against the boxes).
            var ball = scenes.Spawn(prefabs.Ball, World);
            ball.Teleport(new Transform3D(origin + direction));
            physics.SetVelocity(ball, direction * Speed); // creates the body now, ahead of this tick's step
        }
        shots.Pending.Clear();
    }
}

/// <summary>F6 toggles the main camera's post-processing, F7 the sun's shadows.</summary>
internal sealed class ToggleSystem(InputDevices devices, Lighting lighting) : QuerySystem<PostProcess>
{
    protected override void OnUpdate()
    {
        if (devices.WasKeyPressed(Key.F6))
            foreach (var chunk in Query.Chunks)
                foreach (ref var p in chunk.Span1)
                    p.Enabled = !p.Enabled;
        if (devices.WasKeyPressed(Key.F7))
            lighting.Shadows = lighting.Shadows with { Enabled = !lighting.Shadows.Enabled };
    }
}

/// <summary>
/// Goal and body counts top-right, the minimap bottom-right, controls bottom-left, in screen pixels multiplied by the
/// display scale (Window.ContentScale), so the text keeps its size on high-DPI screens. The controls bar shows one short
/// line; H shows every control, wrapped to the window's width.
/// </summary>
internal sealed class HudSystem(GoalCount goal, Draw draw, Window window, RenderTargets targets, Func<RenderTarget> minimap) : GameSystem
{
    private const float FontSize = 20, LineHeight = 26, Padding = 8;
    private const string Short = "H: all controls   Right-drag: orbit   Wheel: zoom   WASD: pan   Click: shoot   V: follow the hero";
    private static readonly string[] All =
    [
        "Right-drag: orbit", "Wheel: zoom", "WASD/arrows: pan", "Left click: shoot",
        "V: follow the hero (WASD/stick: move, Space: jump, Shift: walk, Q: wave)", "Ctrl+click: send nearby robots there",
        "N: navmesh", "R: reset", "F5/F9: save/load", "F6: post-fx", "F7: shadows", "F10: cascades", "C: chain", "F3: field",
        "F4: instancing", "G: crowd", "K: skinning", "L: LOD (--forest)", "I: impostors (--forest)", "T: fast time (--sky)", "H: fewer controls",
    ];
    private static readonly Color Panel = Color.Black.WithAlpha((byte)150);
    private static readonly List<string> Lines = [];
    private static float _barHeight = Padding * 2 + FontSize;
    private Query<Prop> _props = null!;
    private int _shownGoal = -1, _shownBodies = -1;
    private string _text = "";
    private bool _full;

    /// <summary>Whether every control is shown (H toggles it).</summary>
    public bool Full { get => _full; init => _full = value; }
    private int _wrappedWidth = -1;
    private float _wrappedScale;
    private float _barWidth;

    /// <summary>Height of the controls bar at the bottom, in window pixels (it grows with H); labels (Effects3D, Characters) sit just above it.</summary>
    public static float HelpBarHeight(Window window) => _barHeight * window.ContentScale;

    protected override void OnAttach() => _props = World.Query<Prop>();

    protected override void OnUpdate()
    {
        if (goal.Value != _shownGoal || _props.Count != _shownBodies)
        {
            (_shownGoal, _shownBodies) = (goal.Value, _props.Count);
            _text = $"In goal {_shownGoal}   Bodies {_shownBodies}";
        }
        var k = window.ContentScale;
        if (App.Resources.Get<InputDevices>().WasKeyPressed(Key.H))
        {
            _full = !_full;
            _wrappedWidth = -1;
        }
        if (_wrappedWidth != window.Width || _wrappedScale != k) Wrap(k);

        var screen = draw.Screen;
        var bar = HelpBarHeight(window);
        var width = draw.MeasureText(_text, 28 * k).X;
        screen.Rect(new Vector2(window.Width - width - 36 * k, 12 * k), new Vector2(width + 24 * k, 42 * k), Panel);
        screen.Text(_text, new Vector2(window.Width - width - 24 * k, 19 * k), 28 * k, Color.Gold);
        var map = minimap();
        var size = targets.Size(map); // the current size, which a handle doesn't track across Resize
        if (size.X > 0)
        {
            var at = new Vector2(window.Width - size.X - 16 * k, window.Height - size.Y - bar - 16 * k);
            screen.Rect(at - new Vector2(4), size + new Vector2(8), Panel);
            screen.Texture(map, new Rect(at.X, at.Y, size.X, size.Y));
        }
        screen.Rect(new Vector2(0, window.Height - bar), new Vector2(_barWidth, bar), Panel);
        for (var i = 0; i < Lines.Count; i++)
            screen.Text(Lines[i], new Vector2(10 * k, window.Height - bar + (Padding + i * LineHeight) * k), FontSize * k, Color.OffWhite);
    }

    /// <summary>Lays the controls out in lines no wider than the window (only when the width, scale or mode changes).</summary>
    private void Wrap(float k)
    {
        (_wrappedWidth, _wrappedScale) = (window.Width, k);
        Lines.Clear();
        var max = window.Width - 20 * k;
        if (!_full) Lines.Add(Fit(Short, max, k));
        else
        {
            var line = "";
            foreach (var item in All)
            {
                var candidate = line.Length == 0 ? item : line + "   " + item;
                if (line.Length > 0 && draw.MeasureText(candidate, FontSize * k).X > max)
                {
                    Lines.Add(line);
                    candidate = Fit(item, max, k);
                }
                line = candidate;
            }
            if (line.Length > 0) Lines.Add(line);
        }
        _barWidth = 0;
        foreach (var l in Lines) _barWidth = MathF.Max(_barWidth, draw.MeasureText(l, FontSize * k).X);
        _barWidth = MathF.Min(_barWidth + 20 * k, window.Width);
        _barHeight = Padding * 2 + Lines.Count * LineHeight - (LineHeight - FontSize);
    }

    /// <summary>Cuts a line at a word so it fits <paramref name="max"/> pixels (narrow windows).</summary>
    private string Fit(string text, float max, float k)
    {
        while (text.Length > 1 && draw.MeasureText(text, FontSize * k).X > max)
        {
            var cut = text.LastIndexOf(' ', text.Length - 2);
            text = cut > 0 ? text[..cut].TrimEnd() : text[..^1];
        }
        return text;
    }
}
