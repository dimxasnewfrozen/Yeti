namespace Yeti.Physics2D;

/// <summary>
/// Adds 2D rigid-body physics: the <see cref="PhysicsWorld2D"/> and <see cref="CollisionEvents2D"/> resources and a
/// <see cref="Phase.FixedUpdate"/> system that syncs <see cref="RigidBody2D"/>/<see cref="Collider2D"/> entities
/// with the simulation and steps it with the fixed delta. Headless; runs on servers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ordering:</b> the step runs at <see cref="SystemOrder.Physics"/> in <see cref="Phase.FixedUpdate"/>, whatever
/// order plugins are added in. Fixed systems at <see cref="SystemOrder.BeforePhysics"/> run before it (apply forces,
/// set velocities, move kinematic/static bodies there); systems at <see cref="SystemOrder.Default"/> run after it and
/// see this step's <see cref="CollisionEvents2D"/> and the updated <see cref="Transforms.Transform2D"/>s. Writes made
/// after the step are applied at the start of the next step. The resources exist as soon as the plugin is added, so
/// systems can take them through their constructors.
/// </para>
/// <para>
/// <b>Restores:</b> on <see cref="App.WorldRestored"/> (an editor Stop or undo) bodies are created, updated and removed
/// to match the components at once, without stepping, so raycasts and overlaps made in the same frame see them.
/// </para>
/// <para>
/// <b>Scene settings:</b> while the active scene's <see cref="Scenes.SceneSettings.Gravity2D"/> is set, it replaces the
/// gravity (applied in <see cref="Phase.First"/> when it changes); when it goes back to null, or the scene changes to
/// one without it, the configured <c>Gravity</c> is restored.
/// </para>
/// <para>
/// Dynamic bodies should be root entities. Static and kinematic bodies may be children: they follow their
/// parent's current world pose. Enable interpolation on dynamic bodies
/// (<see cref="Transforms.TransformExtensions.EnableInterpolation"/>) for smooth rendering.
/// </para>
/// </remarks>
public sealed class Physics2DPlugin : IPlugin
{
    private readonly Physics2DConfig? _config; // null: the project's

    /// <summary>Creates the plugin with the project's settings (<see cref="ProjectPackages"/>), else the defaults.</summary>
    public Physics2DPlugin() : this(null) { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Settings; null for the project's, else the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of its documented range (PixelsPerMeter or ContactHertz not positive, SubSteps below 1, ...).</exception>
    public Physics2DPlugin(Physics2DConfig? config)
    {
        if (config == null) return;
        Validate(config);
        // Copy so later edits to the caller's config don't half-apply.
        _config = config.Copy();
    }

    private static void Validate(Physics2DConfig config)
    {
        if (!(config.PixelsPerMeter > 0) || !float.IsFinite(config.PixelsPerMeter))
            throw new ArgumentOutOfRangeException(nameof(config), "PixelsPerMeter must be positive.");
        if (config.SubSteps < 1)
            throw new ArgumentOutOfRangeException(nameof(config), "SubSteps must be at least 1.");
        if (!(config.ContactHertz > 0) || !float.IsFinite(config.ContactHertz))
            throw new ArgumentOutOfRangeException(nameof(config), "ContactHertz must be positive.");
        if (!(config.ContactDampingRatio >= 0) || !float.IsFinite(config.ContactDampingRatio))
            throw new ArgumentOutOfRangeException(nameof(config), "ContactDampingRatio must be non-negative.");
        if (config.ContactPushSpeed is { } push && !(push > 0))
            throw new ArgumentOutOfRangeException(nameof(config), "ContactPushSpeed must be positive.");
        if (config.RestitutionThreshold is { } rt && !(rt >= 0))
            throw new ArgumentOutOfRangeException(nameof(config), "RestitutionThreshold must be non-negative.");
        if (config.MaxLinearSpeed is { } max && !(max > 0))
            throw new ArgumentOutOfRangeException(nameof(config), "MaxLinearSpeed must be positive.");
    }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<PhysicsWorld2D>())
            throw new InvalidOperationException("Physics2DPlugin was already added.");
        var config = ProjectPackages.Settings(app, _config, static () => new Physics2DConfig());
        Validate(config);
        var events = app.Resources.Insert(new CollisionEvents2D());
        var physics = app.Resources.Insert(new PhysicsWorld2D(app.World, app.Time, config, events));
        physics.ConfigureResources(app.Resources);
        // Tile maps: tilesets are data assets; without Core's DataAssets, maps collide with every tile solid.
        physics.ConfigureTiles(config.TileCollision, app.Resources.TryGet<Assets.DataAssets>(out var dataAssets) ? dataAssets : null);
        app.AddSystem(Phase.FixedUpdate, new Physics2DSystem(physics, events, app.Resources), SystemOrder.Physics);
        app.WorldRestored += _ =>
        {
            physics.SyncBodies(); // bodies match a restored world before the next step
            events.Clear(); // events from before the restore name entities that may be gone
        };
        if (app.Resources.TryGet<Scenes.ActiveSceneSettings>(out var settings))
            app.AddSystem(Phase.First, new SceneGravity2DSystem(physics, settings, config.Gravity), SystemOrder.Engine + 200);
        app.OnShutdown(_ => physics.Dispose());
    }
}

/// <summary>Runs the physics sync and step once per fixed update.</summary>
internal sealed class Physics2DSystem(PhysicsWorld2D physics, CollisionEvents2D events, Resources resources) : GameSystem
{
    private Scripting.ScriptRunner? _scripts;

    protected override void OnUpdate()
    {
        physics.Step(Delta);
        // Scripts get this step's events right after it (ScriptsPlugin may be added after this plugin, so look it up
        // until found; one dictionary lookup per step while there is none).
        if (_scripts == null) resources.TryGet(out _scripts);
        ScriptEventRaiser2D.Raise(_scripts, events);
    }
}

/// <summary>
/// Applies <see cref="Scenes.SceneSettings.Gravity2D"/> when that field's effective value changes (not on every
/// settings change), so gravity set by the game isn't overwritten by unrelated settings edits. Going back to unset
/// restores the configured gravity.
/// </summary>
internal sealed class SceneGravity2DSystem(PhysicsWorld2D physics, Scenes.ActiveSceneSettings settings, System.Numerics.Vector2 configured) : GameSystem
{
    private int _version;
    private System.Numerics.Vector2? _applied;

    protected override void OnUpdate()
    {
        if (settings.Version == _version) return;
        _version = settings.Version;
        var gravity = settings.HasValue ? settings.Value.Gravity2D : null;
        if (gravity == _applied) return;
        if (gravity is { } g) physics.Gravity = g;
        else physics.Gravity = configured;
        _applied = gravity;
    }
}
