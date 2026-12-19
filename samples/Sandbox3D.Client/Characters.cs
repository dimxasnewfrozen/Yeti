using System.Numerics;
using Microsoft.Extensions.Logging;
using Sandbox3D;
using Yeti;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>
/// M17 on the client: the shared gameplay spawns the hero and the walkers (Sandbox3D.Shared/Hero.cs, Walkers.cs) as
/// controllers, agents and <see cref="AnimationParameters"/>; this adds what only a client has.
/// <list type="bullet">
/// <item>The robot model, its clips and the animation graph (<c>assets/robot.animgraph.data.json</c>): a locomotion blend
/// tree on <c>speed</c>, a jump/fall state machine on <c>jump</c> and <c>grounded</c>, and an upper-body wave layer.</item>
/// <item>IK on the hero: the head looks at the nearest ball (<see cref="LookAtIK"/>), and the feet are placed on the ramp
/// and steps (<see cref="TwoBoneIK.PlaceOnGround"/>) through <see cref="Animators.Raycast"/>, wired to physics.</item>
/// <item>V toggles a third-person camera that follows the hero; there WASD/stick move it relative to the camera, Space
/// jumps, Shift walks and Q waves. Ctrl+click sends the nearby walkers running to the clicked point. N draws the
/// navmesh and the walkers' paths.</item>
/// </list>
/// </summary>
internal static class Characters
{
    public const string GraphPath = "robot.animgraph.data.json";

    public static void Add(App app, string[] args)
    {
        var actions = app.Resources.Get<InputActions>();
        var controls = new HeroControls(
            actions.Vector2("hero.move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindKeys(Key.Left, Key.Right, Key.Up, Key.Down).BindStick(GamepadStick.Left),
            actions.Button("hero.jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown),
            actions.Button("hero.walk").Bind(Key.LeftShift),
            actions.Button("hero.wave").Bind(Key.Q).Bind(GamepadButton.RightFaceLeft),
            actions.Button("hero.camera").Bind(Key.V));
        var view = app.Resources.Insert(new CharacterView
        {
            Follow = args.Contains("--hero") || args.Contains("--hero-platform") || args.Contains("--hero-terrain"),
            NavDebug = args.Contains("--nav-debug"),
            FootIK = !args.Contains("--no-foot-ik"), // hidden: compare foot placement on and off
        });
        var orders = app.Resources.Insert(new WalkOrders());

        // Foot placement casts its rays through physics. Yeti.Client doesn't reference physics; the game wires it, and
        // skips the characters' own capsules by category.
        var physics = app.Resources.Get<PhysicsWorld3D>();
        app.Resources.Get<Animators>().Raycast = (Vector3 origin, Vector3 direction, float distance, out Vector3 point) =>
        {
            var hit = physics.Raycast(origin, direction, distance, ~SandboxPlugin.CharacterCategory, out var info);
            point = info.Point;
            return hit;
        };

        app.AddSystem(Phase.Update, new AttachRobotsSystem(view));
        app.AddSystem(Phase.Update, new HeroLookSystem(view)); // before the animators pose (SystemOrder.Late)
        app.AddSystem(Phase.Update, new CameraToggleSystem(controls, view));
        app.AddSystem(Phase.FixedUpdate, new HeroInputSystem(controls, view), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.FixedUpdate, new WalkOrderSystem(orders, app.Resources.Get<NavMesh3D>()), SystemOrder.BeforePhysics - 300);
        app.AddSystem(Phase.Update, new NavDebugSystem(view, orders, app.Resources.Get<NavMesh3D>(), app.Resources.Get<NavAgents>(), app.Resources.Get<Draw>()));
        app.AddSystem(Phase.Update, new HeroHudSystem(view, app.Resources.Get<Draw>(), app.Resources.Get<Window>(), app.Resources.Get<NavMesh3D>()), SystemOrder.Late + 10);
        Scripted.Add(app, args, view, orders);
    }
}

/// <summary>The hero's input actions (client side).</summary>
internal sealed record HeroControls(InputAction Move, InputAction Jump, InputAction Walk, InputAction Wave, InputAction Camera);

/// <summary>Client state of the M17 characters: the camera mode, the hero and its IK goals, the debug view.</summary>
internal sealed class CharacterView
{
    /// <summary>Whether the camera follows the hero (and the keys drive it) instead of orbiting freely.</summary>
    public bool Follow;

    /// <summary>Whether a scripted run (<c>--hero</c>, ...) writes the hero's input instead of the keys.</summary>
    public bool Scripted;

    /// <summary>Whether the navmesh and the walkers' paths are drawn.</summary>
    public bool NavDebug;

    /// <summary>Whether the hero gets foot placement goals.</summary>
    public bool FootIK = true;

    public Entity Hero, Look, FootLeft, FootRight;

    /// <summary>Hero footsteps counted from animation events.</summary>
    public int Footsteps;

    /// <summary>The hero's position as drawn this frame (interpolated between fixed steps).</summary>
    public Vector3 HeroRenderPosition(Time time)
    {
        if (!Hero.IsAlive) return Vector3.Zero;
        var now = Hero.Get<Transform3D>().Position;
        return Hero.TryGet<PreviousTransform3D>(out var previous) ? Vector3.Lerp(previous.Value.Position, now, (float)time.FixedAlpha) : now;
    }
}

/// <summary>Ctrl+clicked ground points, waiting for the next fixed step; and the last one, for the debug marker.</summary>
internal sealed class WalkOrders
{
    public readonly List<Vector3> Pending = [];
    public Vector3 Last;
    public double LastTime = double.NegativeInfinity;
}

internal struct HasRobot : ITag;

/// <summary>
/// Gives every hero and walker the robot: model, clips and the animation graph. The graph reads the entity's
/// <see cref="AnimationParameters"/>, which shared gameplay already writes. The hero also gets its IK goals: a look-at
/// for the head and a foot-placement goal per foot.
/// </summary>
internal sealed class AttachRobotsSystem(CharacterView view) : GameSystem
{
    private Query<Transform3D, AnimationParameters> _new = null!;
    private CommandBuffer _commands = null!;
    private readonly List<Entity> _heroes = [];
    private Model _model;
    private ModelAnimations _clips;
    private DataAsset<AnimationGraph> _graph;
    private bool _loaded, _failed;

    protected override void OnAttach()
    {
        _new = World.Query<Transform3D, AnimationParameters>().WithoutTag<HasRobot>();
        _commands = World.CreateCommandBuffer();
    }

    protected override void OnUpdate()
    {
        if (_new.Count == 0 || _failed || !Load()) return;
        foreach (var chunk in _new.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                if (!entity.Has<Hero>() && !entity.Has<Walker>() && !entity.Has<Guard>()) continue; // Guard: the --ai-demo robots (AiDemo.cs)
                _commands.Add(entity.Id, new ModelRenderer(_model));
                _commands.Add(entity.Id, new Animator(_clips) { CrossFade = 0.2f });
                _commands.Add(entity.Id, new AnimationGraphPlayer(_graph));
                _commands.AddTag<HasRobot>(entity.Id);
                if (entity.Has<Hero>()) _heroes.Add(entity);
            }
        _commands.Playback();
        foreach (var hero in _heroes)
        {
            view.Hero = hero;
            // The head (with the neck) turns towards the nearest ball; HeroLookSystem moves the target and the weight.
            view.Look = World.CreateEntity(new LookAtIK(hero, "Head") { ChainLength = 2, MaxAngle = 60f, Weight = 0f });
            // The robot's feet hang off its root bone (an IK-target rig), so the legs are named explicitly.
            if (!view.FootIK) continue;
            view.FootLeft = World.CreateEntity(Foot(hero, "L"));
            view.FootRight = World.CreateEntity(Foot(hero, "R"));
        }
        _heroes.Clear();
    }

    private static TwoBoneIK Foot(Entity hero, string side) => new(hero, "Foot." + side)
    {
        MidBone = "LowerLeg." + side,
        RootBone = "UpperLeg." + side,
        PlaceOnGround = true,
        KeepEndRotation = true,
    };

    private bool Load()
    {
        if (_loaded) return true;
        try
        {
            var models = Resources.Get<Models>();
            _model = models.Load("robot.glb");
            _clips = models.LoadAnimations("robot.glb");
            _graph = Resources.Get<DataAssets>().Load<AnimationGraph>(Characters.GraphPath);
            return _loaded = true;
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
        {
            App.Log.LogWarning("No hero or walker robots: {Message}", e.Message);
            _failed = true;
            return false;
        }
    }
}

/// <summary>
/// Before the animators pose: points the hero's look-at at the nearest ball within 12 m (eased, so the head doesn't
/// snap between balls), fades it out when there's none, and turns foot placement off in the air (it would pull the
/// feet down to the ground below).
/// </summary>
internal sealed class HeroLookSystem(CharacterView view) : GameSystem
{
    private const float Range = 12f;
    private Query<Transform3D, Collider3D, Prop> _balls = null!;

    protected override void OnAttach() => _balls = World.Query<Transform3D, Collider3D, Prop>();

    protected override void OnUpdate()
    {
        if (!view.Hero.IsAlive || !view.Look.IsAlive) return;
        var head = view.Hero.Get<Transform3D>().Position + new Vector3(0, 1.6f, 0);
        var best = float.MaxValue;
        var target = Vector3.Zero;
        foreach (var chunk in _balls.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                if (chunk.Span2[i].Shape != Shape3D.Sphere) continue;
                var at = chunk.Span1[i].Position;
                var d = Vector3.DistanceSquared(at, head);
                if (d < best) (best, target) = (d, at);
            }
        var ease = 1f - MathF.Exp(-8f * Delta);
        ref var look = ref view.Look.Get<LookAtIK>();
        var found = best < Range * Range;
        if (found) look.Target = look.Weight < 0.01f ? target : Vector3.Lerp(look.Target, target, ease);
        look.Weight += ((found ? 1f : 0f) - look.Weight) * ease;

        var grounded = view.Hero.TryGet<CharacterControllerState3D>(out var state) && state.IsGrounded;
        var footWeight = grounded ? 1f : 0f;
        var footEase = 1f - MathF.Exp(-(grounded ? 10f : 30f) * Delta);
        foreach (var foot in (ReadOnlySpan<Entity>)[view.FootLeft, view.FootRight])
            if (foot.IsAlive)
            {
                ref var goal = ref foot.Get<TwoBoneIK>();
                goal.Weight += (footWeight - goal.Weight) * footEase;
            }
    }
}

/// <summary>V switches between the free orbit camera and the third-person camera that follows the hero.</summary>
internal sealed class CameraToggleSystem(HeroControls controls, CharacterView view) : GameSystem
{
    protected override void OnUpdate()
    {
        if (controls.Camera.WasPressed) view.Follow = !view.Follow;
    }
}

/// <summary>
/// In the fixed step: turns the keys or stick into the hero's <see cref="HeroInput"/>, relative to where the camera
/// faces. Only in follow mode (otherwise WASD pans the orbit camera and the hero stands still). The shared
/// <see cref="HeroSystem"/> does the rest, as it would on a server with the same input from the network.
/// </summary>
internal sealed class HeroInputSystem(HeroControls controls, CharacterView view) : QuerySystem<OrbitCamera>
{
    protected override void OnUpdate()
    {
        if (view.Scripted || !view.Hero.IsAlive) return;
        ref var input = ref view.Hero.Get<HeroInput>();
        if (!view.Follow)
        {
            input = default;
            return;
        }
        var yaw = 0f;
        foreach (var chunk in Query.Chunks)
            if (chunk.Length > 0) yaw = chunk.Span1[0].Yaw;
        // As the orbit camera pans: forward is where it looks along the ground; the action is y-down (W gives -1).
        var forward = new Vector2(-MathF.Sin(yaw), -MathF.Cos(yaw));
        var right = new Vector2(MathF.Cos(yaw), -MathF.Sin(yaw));
        var stick = controls.Move.Vector;
        input.Move = right * stick.X - forward * stick.Y;
        input.Walk = controls.Walk.IsDown;
        input.Jump |= controls.Jump.WasPressedFixed;
        input.Wave |= controls.Wave.WasPressedFixed;
    }
}

/// <summary>Sends the walkers near each Ctrl+clicked point there (Walkers.Send, shared), on the fixed step.</summary>
internal sealed class WalkOrderSystem(WalkOrders orders, NavMesh3D mesh) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (var point in orders.Pending) Walkers.Send(World, mesh, point, 10f);
        orders.Pending.Clear();
    }
}

/// <summary>N: the navmesh's polygon edges and each walker's path; always: a marker where the last order went.</summary>
internal sealed class NavDebugSystem(CharacterView view, WalkOrders orders, NavMesh3D mesh, NavAgents agents, Draw draw) : QuerySystem<NavAgent>
{
    private readonly List<NavDebugEdge> _edges = [];
    private readonly List<NavOffMeshLink> _links = [];
    private readonly Vector3[] _path = new Vector3[64];
    private int _version = -1;

    protected override void OnUpdate()
    {
        if (App.Time.RealElapsed - orders.LastTime < 2.0)
            draw.SphereWire(orders.Last + new Vector3(0, 0.1f, 0), 0.4f, Color.Gold);
        if (App.Resources.Get<InputDevices>().WasKeyPressed(Key.N)) view.NavDebug = !view.NavDebug;
        if (!view.NavDebug || !mesh.IsReady) return;
        if (_version != mesh.Version)
        {
            _version = mesh.Version;
            mesh.GetDebugEdges(_edges);
            mesh.GetDebugOffMeshLinks(_links);
        }
        var lift = new Vector3(0, 0.05f, 0);
        foreach (var e in _edges)
            draw.Line3D(e.A + lift, e.B + lift, e.IsBoundary ? new Color(40, 120, 255) : new Color(120, 180, 255, 120));
        foreach (var link in _links) draw.Line3D(link.Start + lift, link.End + lift, Color.Orange);
        foreach (var chunk in Query.Chunks)
            foreach (var entity in chunk.Entities)
            {
                var n = agents.GetPath(entity, _path);
                for (var i = 1; i < n; i++) draw.Line3D(_path[i - 1] + lift * 2, _path[i] + lift * 2, Color.Lime);
            }
    }
}

/// <summary>A line about the hero and the navmesh above the help bar, and dust puffs from the hero's footsteps.</summary>
internal sealed class HeroHudSystem(CharacterView view, Draw draw, Window window, NavMesh3D mesh) : GameSystem
{
    private string _text = "";
    private (string? State, bool Grounded, int Steps, int Polys, bool Follow) _shown;

    protected override void OnUpdate()
    {
        var animators = Resources.Get<Animators>();
        foreach (ref readonly var e in animators.Events)
            if (e.Entity == view.Hero && e.Name == "footstep") view.Footsteps++;
        if (!view.Hero.IsAlive) return;
        var state = view.Hero.TryGet<AnimationGraphPlayer>(out var player) ? player.State : null;
        var grounded = view.Hero.TryGet<CharacterControllerState3D>(out var s) && s.IsGrounded;
        var polys = mesh.Data?.PolygonCount ?? 0;
        var now = (state, grounded, view.Footsteps, polys, view.Follow);
        if (now != _shown || _text.Length == 0)
        {
            _shown = now;
            _text = $"Hero: {(view.Follow ? "follow cam" : "V to follow")}, {state ?? "-"}, {(grounded ? "grounded" : "airborne")}, footsteps {view.Footsteps}   Navmesh: {(mesh.IsReady ? $"{polys} polygons" : "baking...")}";
        }
        var k = window.ContentScale;
        draw.Screen.Text(_text, new Vector2(10 * k, window.Height - HudSystem.HelpBarHeight(window) - 52 * k), 20 * k, Color.OffWhite);
    }
}
