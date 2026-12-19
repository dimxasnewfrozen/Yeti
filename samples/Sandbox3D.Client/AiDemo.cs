using System.Numerics;
using Sandbox3D;
using Yeti;
using Yeti.AI;
using Yeti.AI.Navigation;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>
/// M18 phase C, with <c>--ai-demo</c>: two guard robots run <c>assets/guard.bt.data.json</c> (Yeti.AI), a behaviour
/// tree that patrols, chases the hero while it is in sight and searches where it was last seen. They see through a
/// <see cref="Perception"/> cone whose line of sight is a physics raycast (walls block it, characters don't), and walk
/// through <see cref="MoveTo"/> on their <see cref="NavAgent"/>s (the Yeti.AI.Navigation bridge). Their cones are drawn
/// yellow (patrol), orange (search) or red (chase). In Debug builds, Window &gt; Behaviour Tree shows the selected guard's
/// tree live. Everything here is game code: the tree asset, the patrol-point action and the mover system.
/// </summary>
internal static class AiDemo
{
    public const string TreePath = "guard.bt.data.json";

    public static void Add(App app, string[] args)
    {
        if (!args.Contains("--ai-demo")) return;
        app.AddPlugin(new AIPlugin());
        app.AddPlugin(new AINavigationPlugin());
#if DEBUG
        app.AddPlugin(new Yeti.AI.Editor.AIEditorPlugin());
#endif
        app.Resources.Get<BehaviourRegistry>().RegisterAction<PickPatrolPoint>("PickPatrolPoint");

        // Sight is blocked by level geometry, not by characters (the hero's own capsule would block the ray to it).
        var physics = app.Resources.Get<PhysicsWorld3D>();
        app.Resources.Get<AIPerception>().LineOfSight = (from, to, target) =>
            !physics.Raycast(from, to - from, Vector3.Distance(from, to), ~SandboxPlugin.CharacterCategory, out _);

        app.OnStartup(a =>
        {
            var tree = a.Resources.Get<DataAssets>().LoadNow<BehaviourTree>(TreePath);
            // One guard a few meters from the hero, facing it; one on the far side of the sandbox.
            Spawn(a.World, tree, new Vector3(2.5f, 0, 3f), -MathF.PI / 2, seed: 1);
            Spawn(a.World, tree, new Vector3(-8f, 0, -9f), 0f, seed: 2);
            // The hero is what they look for (collected first: no adding components inside a query loop).
            var heroes = new List<Entity>();
            a.World.Query<Hero>().ForEach((ref Hero _, Entity e) => heroes.Add(e));
            foreach (var hero in heroes) hero.Add(new PerceptionSource(team: 0, offset: new Vector3(0, 1.2f / SandboxPlugin.HeroScale, 0)));
        });
        app.AddSystem(Phase.FixedUpdate, new GuardMoveSystem(physics));
        var debug = new GuardDebugSystem(app.Resources.Get<Draw>(), app.Resources.Get<AIAgents>());
        app.AddSystem(Phase.Update, debug);
        app.AddSystem(Phase.RenderUI, new GuardHudSystem(debug, app.Resources.Get<Draw>(), app.Resources.Get<Window>()));
    }

    private static void Spawn(World world, DataAsset<BehaviourTree> tree, Vector3 at, float yaw, uint seed)
    {
        var guard = world.CreateEntity(
            new Transform3D(at, Quaternion.CreateFromYawPitchRoll(yaw, 0, 0), new Vector3(SandboxPlugin.WalkerScale)),
            CharacterController3D.Capsule(Walkers.Radius, Walkers.Height) with { Offset = new Vector3(0, Walkers.Height / 2, 0), Category = SandboxPlugin.CharacterCategory },
            new NavAgent { Speed = Walkers.PatrolSpeed, Acceleration = 12f, Radius = Walkers.Radius + 0.05f, Height = Walkers.Height, StoppingDistance = 0.3f, Facing = yaw },
            new Guard(),
            new AnimationParameters());
        guard.Add(new BehaviourTreeRunner(tree) { TickRate = 20, Seed = seed });
        // The robots are scaled: entity space is 1/WalkerScale of a meter, so the eyes sit 1.3 m up in those units.
        guard.Add(new Perception { SightRange = 12f, SightAngle = 110f, EyeOffset = new Vector3(0, 1.3f / SandboxPlugin.WalkerScale, 0), Team = 1, MemorySeconds = 4f });
        guard.EnableInterpolation();
    }
}

/// <summary>Marks the demo's guard robots (the robot model attaches to them like to walkers).</summary>
internal struct Guard : IComponent
{
    /// <summary>Its vertical speed (gravity), m/s.</summary>
    public float FallSpeed;
}

/// <summary>
/// A game action: picks one of <see cref="Walkers.PatrolPoints"/> at random (the agent's seeded generator) into the
/// Vector3 key <see cref="Key"/>. Always succeeds.
/// </summary>
internal sealed class PickPatrolPoint : IBehaviourAction
{
    /// <summary>Where the point goes (set from the tree's params by the behaviour registry).</summary>
    public BlackboardKeyRef Key = default;

    public BtStatus OnTick(AIContext context)
    {
        var points = Walkers.PatrolPoints;
        context.Blackboard.SetVector3(Key, points[context.Random.Next(points.Length)]);
        return BtStatus.Success;
    }
}

/// <summary>Moves each guard's controller by its agent's desired velocity plus gravity, like the walkers' mover.</summary>
internal sealed class GuardMoveSystem(PhysicsWorld3D physics) : QuerySystem<Transform3D, NavAgent, Guard>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref readonly var agent = ref chunk.Span2[i];
                ref var guard = ref chunk.Span3[i];
                entity.TryGet<CharacterControllerState3D>(out var state);
                guard.FallSpeed = state.IsGrounded ? 0f : MathF.Min(guard.FallSpeed + Walkers.Gravity * Delta, 25f);
                physics.Move(entity, (agent.DesiredVelocity with { Y = -guard.FallSpeed }) * Delta);
                chunk.Span1[i].Rotation = Quaternion.CreateFromYawPitchRoll(agent.Facing, 0, 0);
                entity.TryGet<CharacterControllerState3D>(out state);
                ref var anim = ref entity.Get<AnimationParameters>();
                anim.SetFloat("speed", (agent.DesiredVelocity with { Y = 0 }).Length());
                anim.SetBool("grounded", state.IsGrounded);
            }
    }
}

/// <summary>Draws each guard's sight cone in its mode's colour, a line to what it is chasing, and a status line.</summary>
internal sealed class GuardDebugSystem(Draw draw, AIAgents agents) : QuerySystem<Perception, Guard>
{
    /// <summary>The status lines for <see cref="GuardHudSystem"/> (screen text is drawn in RenderUI).</summary>
    public readonly string?[] Shown = new string?[8];
    public readonly Color[] ShownColors = new Color[8];

    private static readonly Color Patrol = new(250, 220, 80), Search = new(255, 150, 40), Chase = new(255, 60, 50);
    private static readonly string[] Modes = ["patrol", "search", "chase"];
    private readonly string[][] _labels = Enumerable.Range(1, 8).Select(i => Modes.Select(m => $"guard {i}: {m}").ToArray()).ToArray();

    protected override void OnUpdate()
    {
        var n = 0;
        Array.Clear(Shown);
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var e = chunk.Entities[i];
                ref readonly var p = ref chunk.Span1[i];
                if (!agents.TryGetBlackboard(e, out var bb)) continue;
                var mode = bb.Find("mode") is var m and >= 0 ? bb.GetString(m) : null;
                var color = mode == "chase" ? Chase : mode == "search" ? Search : Patrol;
                AIPerception.GetEye(e, p, out var eye, out var forward);
                var half = p.SightAngle * 0.5f * MathF.PI / 180f;
                var range = p.SightRange;
                Vector3 Ray(float a) => eye + new Vector3(forward.X * MathF.Cos(a) - forward.Z * MathF.Sin(a), 0, forward.X * MathF.Sin(a) + forward.Z * MathF.Cos(a)) * range;
                draw.Line3D(eye, Ray(-half), color);
                draw.Line3D(eye, Ray(half), color);
                for (var s = 0; s < 12; s++) draw.Line3D(Ray(-half + 2 * half * s / 12), Ray(-half + 2 * half * (s + 1) / 12), color);
                if (mode == "chase" && bb.IsSet("targetPosition")) draw.Line3D(eye, bb.GetVector3("targetPosition"), Chase);
                if (mode == "search" && bb.IsSet("targetPosition")) draw.SphereWire(bb.GetVector3("targetPosition"), 0.3f, Search);
                if (n == _labels.Length) continue;
                Shown[n] = _labels[n][mode == "chase" ? 2 : mode == "search" ? 1 : 0];
                ShownColors[n++] = color;
            }
    }
}

/// <summary>Draws the guards' status lines, top right.</summary>
internal sealed class GuardHudSystem(GuardDebugSystem debug, Draw draw, Window window) : GameSystem
{
    protected override void OnUpdate()
    {
        var k = window.ContentScale;
        for (var i = 0; i < debug.Shown.Length && debug.Shown[i] is { } line; i++)
            draw.Screen.Text(line, new Vector2(window.Width - 240 * k, (70 + i * 30) * k), 26 * k, debug.ShownColors[i]);
    }
}
