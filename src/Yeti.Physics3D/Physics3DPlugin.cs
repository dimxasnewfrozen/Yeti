using Yeti.Assets;
namespace Yeti.Physics3D;

/// <summary>
/// Adds 3D rigid-body physics: the <see cref="PhysicsWorld3D"/> and <see cref="CollisionEvents3D"/> resources and a
/// <see cref="Phase.FixedUpdate"/> system that syncs <see cref="RigidBody3D"/>/<see cref="Collider3D"/> entities
/// with the simulation and steps it with the fixed delta. Headless; runs on servers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ordering:</b> the step runs at <see cref="SystemOrder.Physics"/> in <see cref="Phase.FixedUpdate"/>, whatever
/// order plugins are added in. Fixed systems at <see cref="SystemOrder.BeforePhysics"/> run before it (apply forces,
/// set velocities, move kinematic/static bodies there); systems at <see cref="SystemOrder.Default"/> run after it and
/// see this step's <see cref="CollisionEvents3D"/> and the updated <see cref="Transforms.Transform3D"/>s. Writes made
/// after the step are applied at the start of the next step. The resources exist as soon as the plugin is added, so
/// systems can take them through their constructors.
/// </para>
/// <para>
/// <b>Restores:</b> on <see cref="App.WorldRestored"/> (an editor Stop or undo) bodies are created, updated and removed
/// to match the components at once, without stepping, so raycasts and overlaps made in the same frame see them.
/// </para>
/// <para>
/// <b>Meshes:</b> registers the headless <see cref="CollisionMeshData"/> loader (<c>.obj</c>, <c>.gltf</c>, <c>.glb</c>)
/// on the app's <see cref="Assets.AssetServer"/>, if it has one, for <see cref="Shape3D.ConvexHull"/> and
/// <see cref="Shape3D.Mesh"/> colliders. A loader the game registered first is kept.
/// </para>
/// <para>
/// <b>Scene settings:</b> while the active scene's <see cref="Scenes.SceneSettings.Gravity3D"/> is set, it replaces the
/// gravity (applied in <see cref="Phase.First"/> when it changes); when it goes back to null, or the scene changes to
/// one without it, the configured <c>Gravity</c> is restored.
/// </para>
/// <para>
/// Dynamic bodies should be root entities. Static and kinematic bodies may be children: they follow their
/// parent's current world pose. Enable interpolation on dynamic bodies
/// (<see cref="Transforms.TransformExtensions.EnableInterpolation"/>) for smooth rendering.
/// </para>
/// <para>
/// It also adds <see cref="Ragdolls"/> (and the shared <see cref="Animation.SkeletonPoses"/>), and moves character
/// controllers whose <see cref="Animation.RootMotion"/> is in <see cref="Animation.RootMotionMode.Controller"/> mode, once
/// per fixed step at <see cref="SystemOrder.Default"/>.
/// </para>
/// <para>
/// The backend is pure C# (no native libraries), so it runs anywhere .NET runs, including headless Linux servers.
/// </para>
/// </remarks>
public sealed class Physics3DPlugin : IPlugin
{
    private readonly Physics3DConfig? _config; // null: the project's

    /// <summary>Creates the plugin with the project's settings (<see cref="ProjectPackages"/>), else the defaults.</summary>
    public Physics3DPlugin() : this(null) { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Settings; null for the project's, else the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A setting is out of its documented range (SubSteps, WorkerCount or SolverIterations below 1, Gravity not finite, ...).
    /// </exception>
    public Physics3DPlugin(Physics3DConfig? config)
    {
        if (config == null) return;
        Validate(config);
        // Copy so later edits to the caller's config don't half-apply.
        _config = config.Copy();
    }

    private static void Validate(Physics3DConfig config)
    {
        if (config.SubSteps < 1)
            throw new ArgumentOutOfRangeException(nameof(config), "SubSteps must be at least 1.");
        if (config.WorkerCount < 1)
            throw new ArgumentOutOfRangeException(nameof(config), "WorkerCount must be at least 1.");
        if (!float.IsFinite(config.Gravity.X) || !float.IsFinite(config.Gravity.Y) || !float.IsFinite(config.Gravity.Z))
            throw new ArgumentOutOfRangeException(nameof(config), "Gravity must be finite.");
        if (config.SolverIterations < 1)
            throw new ArgumentOutOfRangeException(nameof(config), "SolverIterations must be at least 1.");
        if (!Positive(config.ContactFrequency) || !Positive(config.MaxRecoveryVelocity) || !Positive(config.JointFrequency))
            throw new ArgumentOutOfRangeException(nameof(config), "ContactFrequency, MaxRecoveryVelocity and JointFrequency must be positive.");
        if (!NonNegative(config.ContactDampingRatio) || !NonNegative(config.JointDampingRatio) || !NonNegative(config.SleepThreshold)
            || !NonNegative(config.ContactBeginDistance) || !(config.ContactEndDistance >= config.ContactBeginDistance) || !float.IsFinite(config.ContactEndDistance))
            throw new ArgumentOutOfRangeException(nameof(config),
                "Damping ratios, SleepThreshold and ContactBeginDistance must be non-negative, and ContactEndDistance at least ContactBeginDistance.");
        if (config.CollisionMeshMaxVertices < 1 || config.CollisionMeshMaxTriangles < 1 || config.CollisionMeshMaxNodeVisits < 1)
            throw new ArgumentOutOfRangeException(nameof(config), "CollisionMeshMaxVertices, CollisionMeshMaxTriangles and CollisionMeshMaxNodeVisits must be at least 1.");
        if (config.ScatterSpawnBudget < 0)
            throw new ArgumentOutOfRangeException(nameof(config), "ScatterSpawnBudget must be non-negative.");
    }

    private static bool Positive(float v) => v > 0 && float.IsFinite(v);

    private static bool NonNegative(float v) => v >= 0 && float.IsFinite(v);

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<PhysicsWorld3D>())
            throw new InvalidOperationException("Physics3DPlugin was already added.");
        var config = ProjectPackages.Settings(app, _config, static () => new Physics3DConfig());
        Validate(config);
        var events = app.Resources.Insert(new CollisionEvents3D());
        var physics = app.Resources.Insert(new PhysicsWorld3D(app.World, app.Time, config, events));
        physics.ConfigureResources(app.Resources);
        // ConvexHull and Mesh colliders read CollisionMeshData through the asset server; a game's own loader, registered
        // before this plugin, is kept (or replace this one afterwards).
        if (app.Resources.TryGet<Assets.AssetServer>(out var assets))
        {
            if (!assets.HasLoader<CollisionMeshData>())
                assets.Register(new CollisionMeshLoader(new CollisionMeshLimits(config.CollisionMeshMaxVertices, config.CollisionMeshMaxTriangles, config.CollisionMeshMaxNodeVisits)));
            physics.ConfigureAssets(assets);
        }
        app.AddSystem(Phase.FixedUpdate, new Physics3DSystem(physics, events, app.Resources), SystemOrder.Physics);
        // Ragdolls (bodies driving skeleton poses through SkeletonPoses) and root motion moving character controllers.
        var poses = app.Resources.GetOrInsert(() => new Animation.SkeletonPoses());
        var ragdolls = app.Resources.Insert(new Ragdolls(app.World, physics, poses) { Log = app.CreateLogger<Ragdolls>() });
        app.AddSystem(Phase.FixedUpdate, new RagdollSystem(ragdolls), SystemOrder.Physics + 10);
        app.AddSystem(Phase.FixedUpdate, new RootMotionControllerSystem(physics), SystemOrder.Default);
        if (app.Resources.TryGet<AssetServer>(out var scatterAssets)) // colliders for scattered instances near a ScatterFocus
            app.AddSystem(Phase.FixedUpdate, new ScatterColliderSystem(scatterAssets, config.ScatterSpawnBudget), SystemOrder.BeforePhysics);
        app.WorldRestored += _ =>
        {
            physics.SyncBodies(); // bodies match a restored world before the next step
            events.Clear(); // events from before the restore name entities that may be gone
        };
        if (app.Resources.TryGet<Scenes.ActiveSceneSettings>(out var settings))
            app.AddSystem(Phase.First, new SceneGravity3DSystem(physics, settings, config.Gravity), SystemOrder.Engine + 200);
        app.OnShutdown(_ => physics.Dispose());
    }
}

/// <summary>Runs the physics sync and step once per fixed update.</summary>
internal sealed class Physics3DSystem(PhysicsWorld3D physics, CollisionEvents3D events, Resources resources) : GameSystem
{
    private Scripting.ScriptRunner? _scripts;

    protected override void OnUpdate()
    {
        physics.Step(Delta);
        // Scripts get this step's events right after it (ScriptsPlugin may be added after this plugin, so look it up
        // until found; one dictionary lookup per step while there is none).
        if (_scripts == null) resources.TryGet(out _scripts);
        ScriptEventRaiser3D.Raise(_scripts, events);
    }
}

/// <summary>
/// Applies <see cref="Scenes.SceneSettings.Gravity3D"/> when that field's effective value changes (not on every
/// settings change), so gravity set by the game isn't overwritten by unrelated settings edits. Going back to unset
/// restores the configured gravity.
/// </summary>
internal sealed class SceneGravity3DSystem(PhysicsWorld3D physics, Scenes.ActiveSceneSettings settings, System.Numerics.Vector3 configured) : GameSystem
{
    private int _version;
    private System.Numerics.Vector3? _applied;

    protected override void OnUpdate()
    {
        if (settings.Version == _version) return;
        _version = settings.Version;
        var gravity = settings.HasValue ? settings.Value.Gravity3D : null;
        if (gravity == _applied) return;
        if (gravity is { } g) physics.Gravity = g;
        else physics.Gravity = configured;
        _applied = gravity;
    }
}
