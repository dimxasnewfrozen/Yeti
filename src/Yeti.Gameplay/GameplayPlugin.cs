using Yeti.Combat;
using Yeti.Input;
using Yeti.Interaction;

namespace Yeti.Gameplay;

/// <summary>
/// Which of the ready-made behaviours run, and the few settings they share. Turning one off leaves its system out of the
/// game, so your own can take its place; its components stay, as data your system can read.
/// </summary>
public sealed class GameplayConfig
{
    /// <summary>Turn the players' keys, mouse and gamepad into <see cref="CharacterInput"/>. Turn it off on a server that gets its players' input over the network.</summary>
    [Header("Systems")]
    public bool PlayerInput { get; set; } = true;

    /// <summary>Move characters (the Character Mover components). Off: move them yourself from <see cref="CharacterInput"/>.</summary>
    public bool Movement { get; set; } = true;

    /// <summary>Health, damage, death and respawning, contact damage and checkpoints.</summary>
    public bool Health { get; set; } = true;

    /// <summary>Melee attacks, projectile attacks and projectiles.</summary>
    public bool Attacks { get; set; } = true;

    /// <summary>Pickups and what they put into an <see cref="Inventory"/>.</summary>
    public bool Pickups { get; set; } = true;

    /// <summary>Doors.</summary>
    public bool Doors { get; set; } = true;

    /// <summary>Lifts and moving platforms.</summary>
    public bool Platforms { get; set; } = true;

    /// <summary>Spawners.</summary>
    public bool Spawners { get; set; } = true;

    /// <summary>Day clocks, which let the time of day pass.</summary>
    public bool DayClocks { get; set; } = true;

    /// <summary>Saving and loading a game (<see cref="GameSaves"/>). It does nothing until a menu or a script saves.</summary>
    public bool Saves { get; set; } = true;

    /// <summary>Whether members of a <see cref="Team"/> can hurt each other. Off by default.</summary>
    [Header("Rules")]
    public bool FriendlyFire { get; set; }

    /// <summary>In 3D, a character with <see cref="Gameplay.Health"/> dies below this height, so nobody falls forever. -100 by default.</summary>
    [Unit(FieldUnit.Meters)]
    public float FallLimit3D { get; set; } = -100f;

    /// <summary>In 2D, a character with <see cref="Gameplay.Health"/> dies below this point (Y points down, so larger is lower). 10000 by default.</summary>
    [Unit(FieldUnit.Pixels)]
    public float FallLimit2D { get; set; } = 10000f;
}

/// <summary>
/// Adds the ready-made behaviours (docs: Ready-made behaviours): components you set up in the inspector, and the systems
/// that run them in the fixed step. Headless. The movers come from the <c>Yeti.Gameplay.Physics3D</c> and
/// <c>Yeti.Gameplay.Physics2D</c> plugins, enemies that patrol and chase from <c>Yeti.Gameplay.AI</c>, and the follow camera
/// from <c>Yeti.Gameplay.Client</c>.
/// </summary>
/// <remarks>
/// <para><b>Making it yours</b>, from least to most: set a component's values from a script; replace one rule by putting your
/// own subclass in the resources (<see cref="DamageRules"/>, <see cref="PickupRules"/>, <see cref="DoorRules"/>,
/// <see cref="SpawnRules"/>, and the movers' <c>MoveRules3D</c>/<c>MoveRules2D</c>); turn a component's <c>Enabled</c> off on
/// one object; or leave a whole system out with <see cref="GameplayConfig"/> and write your own.</para>
/// <para><b>Events</b> are in <see cref="GameplayEvents"/>, and reach scripts on the objects involved.</para>
/// <para>It adds <see cref="CombatPlugin"/> and <see cref="InteractionPlugin"/> when the app doesn't have them.</para>
/// </remarks>
public sealed class GameplayPlugin : IPlugin
{
    private readonly GameplayConfig? _config; // null: the project's

    /// <summary>Creates the plugin with the project's settings (<see cref="ProjectPackages"/>), else the defaults.</summary>
    public GameplayPlugin() : this(null) { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Settings; null for the project's, else the defaults.</param>
    public GameplayPlugin(GameplayConfig? config) => _config = config;

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<GameplayEvents>()) throw new InvalidOperationException("GameplayPlugin was already added.");
        var config = app.Resources.Insert(ProjectPackages.Settings(app, _config, static () => new GameplayConfig()));
        app.AddPlugin<CombatPlugin>().AddPlugin<InteractionPlugin>();
        var hitboxes = app.Resources.Get<Hitboxes>();
        var finder = app.Resources.Get<InteractionFinder>();
        hitboxes.FriendlyFire |= config.FriendlyFire;

        var events = app.Resources.Insert(new GameplayEvents(app.Resources, app.CreateLogger<GameplayEvents>()));
        var removals = new Removals();
        var bodies = app.Resources.Insert(new CharacterBodies(app.World));
        var space = app.Resources.GetOrInsert(static () => new GameplaySpace());
        var damage = app.Resources.Insert(new Damage());
        var hold = app.Resources.GetOrInsert(static () => new PlayerHold());
        var conditions = app.Resources.GetOrInsert(() => new GameConditions(app.CreateLogger<GameConditions>()));
        app.Resources.GetOrInsert(static () => new DamageRules());
        app.Resources.GetOrInsert(static () => new PickupRules());
        app.Resources.GetOrInsert(static () => new DoorRules());
        app.Resources.GetOrInsert(static () => new SpawnRules());

        app.AddSystem(Phase.First, new EventsFrameSystem(events), SystemOrder.Engine + 6);
        app.AddSystem(Phase.FixedUpdate, new EventsStepSystem(events), SystemOrder.Engine + 6);
        app.AddSystem(Phase.FixedUpdate, new TeamSystem(), GameplayOrder.Setup);
        app.AddSystem(Phase.FixedUpdate, new DeliverSystem(events, removals), GameplayOrder.Events);

        if (config.PlayerInput)
        {
            var actions = app.Resources.Require<InputActions>("GameplayPlugin's player input", "Keep DefaultPlugins.Input, or turn GameplayConfig.PlayerInput off.");
            app.OnStartup(_ => GameplayActions.AddMissing(actions));
            app.AddSystem(Phase.FixedUpdate, new PlayerInputSystem(actions, hold), GameplayOrder.Input);
        }
        app.AddSystem(Phase.FixedUpdate, new UsableWhenSystem(conditions), GameplayOrder.Use - 1);
        app.AddSystem(Phase.FixedUpdate, new UseSystem(finder), GameplayOrder.Use);
        if (config.Saves) GameSaves.Install(app);
        if (config.Pickups) app.AddSystem(Phase.FixedUpdate, new PickupSystem(events, bodies, finder, removals, damage), GameplayOrder.Use + 1);
        if (config.Doors) app.AddSystem(Phase.FixedUpdate, new DoorSystem(events, bodies, finder), GameplayOrder.Use + 2);
        if (config.Platforms) app.AddSystem(Phase.FixedUpdate, new PlatformSystem(events), GameplayOrder.Use + 3);
        if (config.Attacks)
        {
            app.AddSystem(Phase.FixedUpdate, new MeleeAttackSystem(events, hitboxes), GameplayOrder.Attacks);
            app.AddSystem(Phase.FixedUpdate, new ProjectileAttackSystem(events, removals), GameplayOrder.Attacks + 1);
            app.AddSystem(Phase.FixedUpdate, new ProjectileSystem(events, bodies, space, damage, removals), GameplayOrder.Attacks + 2);
        }
        if (config.Health)
        {
            app.AddSystem(Phase.FixedUpdate, new HealthSetupSystem(), GameplayOrder.Setup + 10); // after the movers, which know the body's size
            app.AddSystem(Phase.FixedUpdate, new ContactDamageSystem(bodies, damage), GameplayOrder.Health);
            app.AddSystem(Phase.FixedUpdate, new HealthSystem(config, events, hitboxes, bodies, damage, removals), GameplayOrder.Health + 1);
        }
        if (config.DayClocks) app.AddSystem(Phase.FixedUpdate, new DayClockSystem(events), GameplayOrder.Use + 4);
        if (config.Spawners) app.AddSystem(Phase.FixedUpdate, new SpawnerSystem(events, bodies), GameplayOrder.Health + 5);
    }
}

/// <summary>Where the behaviours' systems run in <see cref="Phase.FixedUpdate"/>, for systems of your own that go before or after one.</summary>
public static class GameplayOrder
{
    /// <summary>New characters get what they need; teams are passed on.</summary>
    public const int Setup = SystemOrder.BeforePhysics - 300;

    /// <summary>The players' controls become <see cref="CharacterInput"/>.</summary>
    public const int Input = SystemOrder.BeforePhysics - 250;

    /// <summary>Enemies decide where to go, after sensing and before navigation.</summary>
    public const int Brains = SystemOrder.BeforePhysics - 150;

    /// <summary>Using things, pickups, doors and platforms, which move before the physics step.</summary>
    public const int Use = SystemOrder.BeforePhysics - 60;

    /// <summary>Characters move, after the physics step.</summary>
    public const int Movement = SystemOrder.Default - 10;

    /// <summary>Attacks start and stop, and projectiles fly.</summary>
    public const int Attacks = SystemOrder.Default + 20;

    /// <summary>Contact damage, hits, death and respawning, after the hitboxes were tested (<see cref="CombatConfig.StepOrder"/>).</summary>
    public const int Health = SystemOrder.Late + 10;

    /// <summary>The step's events reach scripts.</summary>
    public const int Events = SystemOrder.Late + 100;
}
