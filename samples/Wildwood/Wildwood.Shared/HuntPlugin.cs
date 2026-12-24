using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Assets;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Wildwood;

/// <summary>Wildwood's settings: what differs between the client, the tests and the editor.</summary>
public sealed class HuntConfig
{
    /// <summary>Load <see cref="HuntPlugin.MainScene"/> at startup (off when the editor opens it instead).</summary>
    public bool LoadScene { get; init; } = true;

    /// <summary>Let the <see cref="AutopilotSystem"/> play the hunt (the smoke flow and tests).</summary>
    public bool Autopilot { get; init; }
}

/// <summary>
/// Wildwood's gameplay: a hunter follows a creature's tracks through a forest to a clearing and takes it with a bow.
/// Adds physics and the game's systems (the hunter, arrows, the creature, the tracks, the hunt's flow) and loads the
/// level. Code finds everything by component; positions, routes and tuning are the level's, the prefabs' and
/// <c>hunt.data.json</c>'s. Headless: the client, the tests and the editor all add it.
/// </summary>
public sealed class HuntPlugin(HuntConfig? config) : IPlugin
{
    /// <summary>The level, relative to the asset root.</summary>
    public const string MainScene = "wildwood.scene.json";

    /// <summary>Collision categories (bit flags): the hunter and the creature, trees and props, arrows' targets.</summary>
    public const uint CharacterCategory = 1u << 1, TreeCategory = 1u << 5;

    /// <summary>The default settings (the editor creates the plugin this way).</summary>
    public HuntPlugin() : this(null) { }

    /// <summary>The settings in use.</summary>
    public HuntConfig Config { get; } = config ?? new HuntConfig();

    /// <inheritdoc />
    public void Build(App app)
    {
        app.AddPlugin(new Physics3DPlugin());
        var hunt = app.Resources.Insert(new HuntState());
        var physics = app.Resources.Get<PhysicsWorld3D>();

        app.AddSystem(Phase.FixedUpdate, new HuntSetupSystem(hunt), SystemOrder.BeforePhysics - 400);
        if (Config.Autopilot) app.AddSystem(Phase.FixedUpdate, new AutopilotSystem(hunt), SystemOrder.BeforePhysics - 100);
        app.AddSystem(Phase.FixedUpdate, new HunterSystem(hunt, physics));
        app.AddSystem(Phase.FixedUpdate, new ArrowSystem(hunt, physics), SystemOrder.Default + 10);
        app.AddSystem(Phase.FixedUpdate, new CreatureSystem(hunt), SystemOrder.Default + 20);
        app.AddSystem(Phase.FixedUpdate, new TrackSystem(hunt), SystemOrder.Default + 30);
        app.AddSystem(Phase.FixedUpdate, new HuntFlowSystem(hunt), SystemOrder.Late + 10);

        // The editor opened a level, or its Stop put the edited one back: the hunt starts over with it.
        app.WorldRestored += _ =>
        {
            if (hunt.Hunter.IsAlive) return;
            hunt.Reset();
            hunt.Generation++;
        };

        app.OnStartup(a =>
        {
            if (Config.LoadScene) Spawn(a, hunt);
        });
    }

    /// <summary>Spawns the level (again): deletes what a previous spawn made and resets the hunt.</summary>
    public static void Spawn(App app, HuntState hunt)
    {
        if (hunt.LevelRoots.Count == 0)
        {
            // The level the editor opened: its top-level entities.
            foreach (var chunk in app.World.Query<Authored>().Chunks)
                foreach (var e in chunk.Entities)
                    if (!e.Parent.IsAlive) hunt.LevelRoots.Add(e);
        }
        foreach (var e in hunt.LevelRoots)
            if (e.IsAlive) e.DeleteTree();
        hunt.Reset();
        var scenes = app.Resources.Get<Scenes>();
        try
        {
            if (!hunt.Scene.IsValid) hunt.Scene = scenes.Load(MainScene);
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
        {
            app.Log.LogError("Wildwood: no level ({Message}); run Wildwood.Client --build-world to make it", e.Message);
            return;
        }
        var roots = new Entity[scenes.Get(hunt.Scene).RootCount];
        scenes.SpawnAll(hunt.Scene, app.World, roots);
        hunt.LevelRoots.AddRange(roots);
        hunt.Generation++;
        HuntSetupSystem.Find(app.World, hunt);
    }
}

/// <summary>
/// The hunt's state that isn't in components: the entities it keeps finding, the phase, and the events of the hunt. A
/// resource.
/// </summary>
public sealed class HuntState
{
    private readonly List<HuntEvent> _events = [];

    /// <summary>The loaded level (kept loaded: it holds the prefabs' assets).</summary>
    public SceneHandle Scene;

    /// <summary>The level's top-level entities.</summary>
    public readonly List<Entity> LevelRoots = [];

    /// <summary>Grows each time the level is (re)spawned, so the client re-attaches its camera.</summary>
    public int Generation;

    /// <summary>The hunter and the creature (found by component; not alive until the level is in).</summary>
    public Entity Hunter, Creature;

    /// <summary>The track to find next (its link root), or none once the trail is done.</summary>
    public Entity NextTrack;

    /// <summary>Where the hunt stands.</summary>
    public HuntPhase Phase;

    /// <summary>Seconds in the current phase (game time).</summary>
    public float PhaseTime;

    /// <summary>Seconds since the level was spawned (game time).</summary>
    public float Elapsed;

    /// <summary>Set (by the client's restart key, or a test) to spawn the level again on the next fixed step.</summary>
    public bool RestartRequested;

    /// <summary>Every event so far; read with a cursor (<see cref="EventCount"/>), like a log.</summary>
    public IReadOnlyList<HuntEvent> Events => _events;

    /// <summary>How many events there have been (a reader keeps the count it has seen).</summary>
    public int EventCount => _events.Count;

    /// <summary>The tuning of the hunter, or the defaults until its data asset is loaded.</summary>
    public HuntTuning Tuning = new();

    /// <summary>Records an event.</summary>
    public void Add(HuntEventKind kind, Vector3 position, Entity entity = default) => _events.Add(new HuntEvent(kind, position, entity));

    /// <summary>Moves to <paramref name="phase"/>.</summary>
    public void Enter(HuntPhase phase)
    {
        Phase = phase;
        PhaseTime = 0f;
    }

    /// <summary>Forgets the spawned level (before it is spawned again).</summary>
    public void Reset()
    {
        LevelRoots.Clear();
        Hunter = Creature = NextTrack = default;
        Phase = HuntPhase.Tracking;
        PhaseTime = Elapsed = 0f;
        RestartRequested = false;
        _events.Clear();
    }
}

/// <summary>
/// Finds the hunter, the creature and their tuning by component once the level is in (also a level the editor opened
/// before Play), points the creature at the first stop of its instance's route, and handles restarts.
/// </summary>
public sealed class HuntSetupSystem(HuntState hunt) : GameSystem
{
    /// <inheritdoc />
    protected override void OnUpdate()
    {
        if (hunt.RestartRequested)
        {
            HuntPlugin.Spawn(App, hunt);
            return;
        }
        Find(World, hunt);
        if (hunt.Hunter.IsAlive && hunt.Hunter.TryGet<Hunter>(out var h) && Resources.Get<DataAssets>().TryGet(h.Tuning, out var tuning))
            hunt.Tuning = tuning;
    }

    /// <summary>Finds the hunter and the creature, and starts each creature on its instance's route.</summary>
    public static void Find(World world, HuntState hunt)
    {
        if (!hunt.Hunter.IsAlive) hunt.Hunter = First<Hunter>(world);
        if (!hunt.Creature.IsAlive) hunt.Creature = First<Creature>(world);
        foreach (var chunk in world.Query<Creature>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var creature = ref chunk.Span1[i];
                if (creature.Target.IsAlive || creature.Mood == CreatureMood.Down) continue;
                if (Placement.InstanceOf<CreatureRoute>(chunk.Entities[i], out var route) && route.Start.IsAlive) creature.Target = route.Start;
            }
    }

    private static Entity First<T>(World world) where T : struct, IComponent
    {
        foreach (var chunk in world.Query<T>().Chunks)
            if (chunk.Length > 0) return chunk.Entities[0];
        return default;
    }
}

/// <summary>
/// World-space helpers for the characters, which stay inside their linked prefab instances: each is the content of a
/// link root placed in the level, so its <c>Transform3D</c> is relative to that root.
/// </summary>
public static class Placement
{
    /// <summary>The rotation for facing world yaw <paramref name="yaw"/> (radians about +Y), relative to the entity's parent.</summary>
    public static Quaternion LocalYaw(Entity entity, float yaw) =>
        Quaternion.Normalize(Quaternion.Concatenate(Quaternion.CreateFromYawPitchRoll(yaw, 0, 0), Quaternion.Conjugate(ParentRotation(entity))));

    /// <summary>The rotation, relative to the entity's parent, that gives it world rotation <paramref name="world"/>.</summary>
    public static Quaternion LocalRotation(Entity entity, Quaternion world) =>
        Quaternion.Normalize(Quaternion.Concatenate(world, Quaternion.Conjugate(ParentRotation(entity))));

    /// <summary>The entity's facing in world space, as a yaw about +Y (0 faces +Z).</summary>
    public static float WorldYaw(Entity entity)
    {
        var forward = Vector3.Transform(Vector3.UnitZ, Quaternion.Concatenate(entity.Get<Transform3D>().Rotation, ParentRotation(entity)));
        return MathF.Atan2(forward.X, forward.Z);
    }

    /// <summary>The world position <paramref name="world"/> in the entity's parent space.</summary>
    public static Vector3 ToLocal(Entity entity, Vector3 world)
    {
        Matrix4x4.Invert(entity.ParentWorldMatrix(), out var toLocal);
        return Vector3.Transform(world, toLocal);
    }

    /// <summary>The link root of the prefab instance the entity belongs to (itself when it isn't linked content).</summary>
    public static Entity InstanceRoot(Entity entity)
    {
        for (var e = entity; e.IsAlive; e = e.Parent)
            if (e.Has<SceneLink>()) return e;
        return entity;
    }

    /// <summary>A per-instance component on the entity's link root, if it has one.</summary>
    public static bool InstanceOf<T>(Entity entity, out T value) where T : struct, IComponent => InstanceRoot(entity).TryGet(out value);

    /// <summary>A unit vector for world yaw and pitch (radians; yaw 0 is +Z, pitch up positive).</summary>
    public static Vector3 Direction(float yaw, float pitch) =>
        new(MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch), MathF.Cos(yaw) * MathF.Cos(pitch));

    private static Quaternion ParentRotation(Entity entity) =>
        entity.Parent.IsAlive && Matrix4x4.Decompose(entity.ParentWorldMatrix(), out _, out var r, out _) ? r : Quaternion.Identity;
}
