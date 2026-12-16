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
/// Bodies use the <see cref="Transforms.Transform2D"/> pose as world space: make physics entities roots, or
/// children of parents that don't move. Enable interpolation on dynamic bodies
/// (<see cref="Transforms.TransformExtensions.EnableInterpolation"/>) for smooth rendering.
/// </para>
/// </remarks>
public sealed class Physics2DPlugin : IPlugin
{
    private readonly Physics2DConfig _config;

    /// <summary>Creates the plugin with default settings.</summary>
    public Physics2DPlugin() : this(null) { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Settings; null for defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">PixelsPerMeter isn't positive or SubSteps is below 1.</exception>
    public Physics2DPlugin(Physics2DConfig? config)
    {
        config ??= new Physics2DConfig();
        if (!(config.PixelsPerMeter > 0) || !float.IsFinite(config.PixelsPerMeter))
            throw new ArgumentOutOfRangeException(nameof(config), "PixelsPerMeter must be positive.");
        if (config.SubSteps < 1)
            throw new ArgumentOutOfRangeException(nameof(config), "SubSteps must be at least 1.");
        // Copy so later edits to the caller's config don't half-apply.
        _config = new Physics2DConfig
        {
            Gravity = config.Gravity,
            PixelsPerMeter = config.PixelsPerMeter,
            SubSteps = config.SubSteps,
        };
    }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<PhysicsWorld2D>())
            throw new InvalidOperationException("Physics2DPlugin was already added.");
        var events = app.Resources.Insert(new CollisionEvents2D());
        var physics = app.Resources.Insert(new PhysicsWorld2D(app.World, _config, events));
        app.AddSystem(Phase.FixedUpdate, new Physics2DSystem(physics), SystemOrder.Physics);
        app.OnShutdown(_ => physics.Dispose());
    }
}

/// <summary>Runs the physics sync and step once per fixed update.</summary>
internal sealed class Physics2DSystem(PhysicsWorld2D physics) : GameSystem
{
    protected override void OnUpdate() => physics.Step(Delta);
}
