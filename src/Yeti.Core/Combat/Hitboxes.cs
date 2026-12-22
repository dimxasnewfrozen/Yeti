using System.Numerics;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Yeti.Combat;

/// <summary>
/// A volume that hits: a sword's blade, a fist, an explosion. While <see cref="Active"/>, every fixed step tests it
/// against <see cref="Hurtbox"/>es and raises a <see cref="HitEvent"/> the first time it overlaps each victim in that
/// activation window (see <see cref="Hitboxes"/>).
/// </summary>
/// <remarks>
/// <para>Put it on the attacking character itself or on a child entity (a weapon); <see cref="Shape"/> follows that
/// entity's world transform. <see cref="Owner"/> is who attacks: hits name it, and it never hits its own hurtboxes.</para>
/// <para><c>new Hitbox()</c> is inactive, on layer 1, hits every layer and has no team. Plain data: it saves in scenes and
/// can replicate.</para>
/// </remarks>
[SceneName("yeti.hitbox")]
public struct Hitbox : IComponent
{
    /// <summary>The volume, relative to this entity.</summary>
    public CombatShape Shape;

    /// <summary>Who attacks with it; null (default) means this entity.</summary>
    public Entity Owner;

    /// <summary>A name for animation events to toggle it by (<c>hitbox_on:sword</c>); optional.</summary>
    public string? Name;

    /// <summary>A number the game gives it (which attack, which limb), copied into its hits.</summary>
    public int Id;

    /// <summary>The layers this hitbox is on (bit flags), tested against <see cref="Hurtbox.Mask"/>. 1 by default.</summary>
    public uint Layer;

    /// <summary>The hurtbox layers it hits (bit flags), tested against <see cref="Hurtbox.Layer"/>. All by default.</summary>
    public uint Mask;

    /// <summary>
    /// The attacker's team; 0 is none. A hitbox doesn't hit a hurtbox of the same nonzero team unless
    /// <see cref="Hitboxes.FriendlyFire"/> is set.
    /// </summary>
    public int Team;

    /// <summary>
    /// Whether it hits now. Turning it on (here, with <see cref="Hitboxes.Activate"/> or by an animation event) opens a new
    /// window: victims hit in the previous window can be hit again.
    /// </summary>
    public bool Active;

    /// <summary>
    /// Counts activations made with <see cref="Hitboxes.Activate"/>, so a window opened and closed between two fixed
    /// steps still tests once. Not saved.
    /// </summary>
    [Transient] public int Activations;

    /// <summary>An inactive hitbox on layer 1 that hits every layer, without a team.</summary>
    public Hitbox()
    {
        Shape = CombatShape.Sphere(0.5f);
        Layer = 1;
        Mask = uint.MaxValue;
    }

    /// <summary>An inactive hitbox of <paramref name="shape"/> for <paramref name="owner"/>.</summary>
    public Hitbox(CombatShape shape, Entity owner = default, string? name = null) : this()
    {
        Shape = shape;
        Owner = owner;
        Name = name;
    }
}

/// <summary>
/// A volume that can be hit: a body, a head, a weak spot. Put one or more on a character or its children;
/// <see cref="Owner"/> is the victim hits name (each victim is hit once per window, however many hurtboxes overlap).
/// </summary>
/// <remarks><c>new Hurtbox()</c> is enabled, on layer 1, can be hit by every layer and has no team.</remarks>
[SceneName("yeti.hurtbox")]
public struct Hurtbox : IComponent
{
    /// <summary>The volume, relative to this entity.</summary>
    public CombatShape Shape;

    /// <summary>Who gets hurt; null (default) means this entity.</summary>
    public Entity Owner;

    /// <summary>A number the game gives it (head, body, weak spot), copied into hits.</summary>
    public int Id;

    /// <summary>The layers this hurtbox is on (bit flags), tested against <see cref="Hitbox.Mask"/>. 1 by default.</summary>
    public uint Layer;

    /// <summary>The hitbox layers that can hit it (bit flags), tested against <see cref="Hitbox.Layer"/>. All by default.</summary>
    public uint Mask;

    /// <summary>The victim's team; 0 is none.</summary>
    public int Team;

    /// <summary>Whether it can be hit (turn off for invulnerability frames). True by default.</summary>
    public bool Enabled;

    /// <summary>An enabled hurtbox on layer 1, hit by every layer, without a team.</summary>
    public Hurtbox()
    {
        Shape = CombatShape.Sphere(0.5f);
        Layer = 1;
        Mask = uint.MaxValue;
        Enabled = true;
    }

    /// <summary>An enabled hurtbox of <paramref name="shape"/> for <paramref name="owner"/>.</summary>
    public Hurtbox(CombatShape shape, Entity owner = default) : this()
    {
        Shape = shape;
        Owner = owner;
    }
}

/// <summary>A hitbox overlapped a victim's hurtbox for the first time in its activation window.</summary>
public readonly struct HitEvent
{
    /// <summary>Creates an event.</summary>
    public HitEvent(Entity attacker, Entity victim, Entity hitbox, Entity hurtbox, int hitboxId, int hurtboxId, Vector3 point, int window)
    {
        Attacker = attacker;
        Victim = victim;
        Hitbox = hitbox;
        Hurtbox = hurtbox;
        HitboxId = hitboxId;
        HurtboxId = hurtboxId;
        Point = point;
        Window = window;
    }

    /// <summary>The hitbox's <see cref="Hitbox.Owner"/> (or the hitbox entity).</summary>
    public Entity Attacker { get; }

    /// <summary>The hurtbox's <see cref="Hurtbox.Owner"/> (or the hurtbox entity).</summary>
    public Entity Victim { get; }

    /// <summary>The entity with the <see cref="Combat.Hitbox"/>.</summary>
    public Entity Hitbox { get; }

    /// <summary>The entity with the <see cref="Combat.Hurtbox"/> that was overlapped.</summary>
    public Entity Hurtbox { get; }

    /// <summary>The hitbox's <see cref="Combat.Hitbox.Id"/>.</summary>
    public int HitboxId { get; }

    /// <summary>The hurtbox's <see cref="Combat.Hurtbox.Id"/>.</summary>
    public int HurtboxId { get; }

    /// <summary>A world point on the contact (between the two volumes).</summary>
    public Vector3 Point { get; }

    /// <summary>Which activation window of the hitbox this is (counts up from 1).</summary>
    public int Window { get; }

    /// <inheritdoc />
    public override string ToString() => $"HitEvent({Attacker} -> {Victim}, hitbox {HitboxId}, window {Window}, at {Point})";
}

/// <summary>
/// Runs <see cref="Hitbox"/>es against <see cref="Hurtbox"/>es once per fixed step and reports <see cref="HitEvent"/>s,
/// each victim at most once per activation window. A headless resource added by <see cref="CombatPlugin"/>.
/// </summary>
/// <remarks>
/// <para><b>Rules</b> (mechanism only: damage, knockback and the like are the game's): an active hitbox hits a hurtbox
/// when they overlap, the hurtbox is enabled, the owners differ, each one's layer is in the other's mask, and their teams
/// differ (or either is 0, or <see cref="FriendlyFire"/> is on). A victim is the hurtbox's owner: a window hits each
/// victim once, through the first of its hurtboxes found. Within a step, hits come in a stable order (the hitboxes' and
/// hurtboxes' query order), so the same world gives the same events on every machine.</para>
/// <para><b>Events</b> go to <see cref="Events"/> (this step's, until the next step) and to scripts
/// (<c>IScriptHandler&lt;HitEvent&gt;</c>) on the attacker, the victim, and the hitbox and hurtbox entities when they differ
/// from those.</para>
/// <para><b>Animation windows:</b> <see cref="HandleAnimationEvent"/> turns event names like <c>hitbox_on:sword</c> and
/// <c>hitbox_off:sword</c> into <see cref="Activate"/>/<see cref="Deactivate"/> of the owner's hitbox named <c>sword</c>.
/// Clients feed it their animation events automatically; servers feed it events from <c>AnimationTiming</c>.</para>
/// <para><b>Cost:</b> every active hitbox against every hurtbox, after a bounding-sphere test; fine for dozens of
/// fighters. Steady state allocates nothing.</para>
/// </remarks>
public sealed class Hitboxes
{
    /// <summary>A hitbox's current activation and whom it has hit in it.</summary>
    private sealed class Window
    {
        public Entity Entity;
        public bool WasActive;
        public int Activations;
        public int Count;
        public long Seen;
        public readonly List<Entity> Victims = [];
    }

    /// <summary>A hurtbox in world space for this step.</summary>
    private struct HurtItem
    {
        public Entity Entity, Owner;
        public WorldShape Shape;
        public uint Layer, Mask;
        public int Team, Id;
    }

    private readonly Query<Hitbox> _hitboxes;
    private readonly Query<Hurtbox> _hurtboxes;
    private readonly Dictionary<int, Window> _windows = new();
    private readonly List<int> _stale = [];
    private HitEvent[] _events = new HitEvent[16];
    private HurtItem[] _hurt = new HurtItem[32];
    private int _eventCount, _hurtCount;
    private long _step;

    internal Hitboxes(World world)
    {
        _hitboxes = world.Query<Hitbox>();
        _hurtboxes = world.Query<Hurtbox>();
    }

    /// <summary>Whether hitboxes hit hurtboxes of their own (nonzero) team. False by default.</summary>
    public bool FriendlyFire { get; set; }

    /// <summary>The animation event prefix that activates a named hitbox. <c>"hitbox_on:"</c> by default.</summary>
    public string OnPrefix { get; set; } = "hitbox_on:";

    /// <summary>The animation event prefix that deactivates a named hitbox. <c>"hitbox_off:"</c> by default.</summary>
    public string OffPrefix { get; set; } = "hitbox_off:";

    /// <summary>Where hits also go; found by the system when the app has scripts.</summary>
    internal ScriptRunner? Scripts { get; set; }

    /// <summary>This step's hits (until the next step's overlap test). The buffer is reused; copy what you keep.</summary>
    public ReadOnlySpan<HitEvent> Events => _events.AsSpan(0, _eventCount);

    /// <summary>
    /// Turns <paramref name="hitbox"/> on and opens a new window (even if it was on: a new swing can hit the same victims
    /// again). Tested on the next step even if turned off before it. False without a <see cref="Hitbox"/>.
    /// </summary>
    public bool Activate(Entity hitbox)
    {
        if (!hitbox.IsAlive || !hitbox.Has<Hitbox>()) return false;
        ref var h = ref hitbox.Get<Hitbox>();
        h.Active = true;
        h.Activations++;
        return true;
    }

    /// <summary>Turns <paramref name="hitbox"/> off. False without a <see cref="Hitbox"/>.</summary>
    public bool Deactivate(Entity hitbox)
    {
        if (!hitbox.IsAlive || !hitbox.Has<Hitbox>()) return false;
        hitbox.Get<Hitbox>().Active = false;
        return true;
    }

    /// <summary>
    /// The hitbox owned by <paramref name="owner"/> (its <see cref="Hitbox.Owner"/>, or the entity itself when that is
    /// null) and named <paramref name="name"/>, or a null entity.
    /// </summary>
    public Entity Find(Entity owner, ReadOnlySpan<char> name)
    {
        foreach (var chunk in _hitboxes.Chunks)
        {
            var span = chunk.Span1;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var h = ref span[i];
                var entity = chunk.Entities[i];
                if ((h.Owner == default ? entity : h.Owner) == owner && h.Name != null && name.SequenceEqual(h.Name)) return entity;
            }
        }
        return default;
    }

    /// <summary>
    /// Handles an animation event of <paramref name="owner"/>: <see cref="OnPrefix"/><c>name</c> activates and
    /// <see cref="OffPrefix"/><c>name</c> deactivates the owner's hitbox called <c>name</c> (see <see cref="Find"/>).
    /// Returns whether a hitbox changed. Other events are ignored. Allocation-free.
    /// </summary>
    public bool HandleAnimationEvent(Entity owner, string eventName)
    {
        if (string.IsNullOrEmpty(eventName)) return false;
        bool on;
        ReadOnlySpan<char> name;
        if (eventName.StartsWith(OnPrefix, StringComparison.Ordinal))
        {
            on = true;
            name = eventName.AsSpan(OnPrefix.Length);
        }
        else if (eventName.StartsWith(OffPrefix, StringComparison.Ordinal))
        {
            on = false;
            name = eventName.AsSpan(OffPrefix.Length);
        }
        else return false;
        var hitbox = Find(owner, name);
        if (hitbox == default) return false;
        return on ? Activate(hitbox) : Deactivate(hitbox);
    }

    /// <summary>The number of victims <paramref name="hitbox"/> has hit in its current window.</summary>
    public int VictimCount(Entity hitbox) =>
        _windows.TryGetValue(hitbox.Id, out var w) && w.Entity == hitbox ? w.Victims.Count : 0;

    /// <summary>One overlap pass: called by the system each fixed step. Clears and refills <see cref="Events"/>.</summary>
    public void Step()
    {
        _eventCount = 0;
        _step++;
        GatherHurtboxes();
        foreach (var chunk in _hitboxes.Chunks)
        {
            var span = chunk.Span1;
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref readonly var h = ref span[i];
                var window = WindowOf(entity);
                window.Seen = _step;
                var opened = h.Activations != window.Activations || h.Active && !window.WasActive;
                window.Activations = h.Activations;
                window.WasActive = h.Active;
                if (opened)
                {
                    window.Count++;
                    window.Victims.Clear();
                }
                if (!h.Active && !opened) continue;
                TestHitbox(entity, h, window);
            }
        }
        SweepWindows();
        RaiseEvents();
    }

    private void GatherHurtboxes()
    {
        _hurtCount = 0;
        foreach (var chunk in _hurtboxes.Chunks)
        {
            var span = chunk.Span1;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var h = ref span[i];
                if (!h.Enabled) continue;
                var entity = chunk.Entities[i];
                if (_hurtCount == _hurt.Length) Array.Resize(ref _hurt, _hurt.Length * 2);
                _hurt[_hurtCount++] = new HurtItem
                {
                    Entity = entity, Owner = h.Owner == default ? entity : h.Owner, Shape = h.Shape.ToWorld(WorldTransforms.WorldOf(entity)),
                    Layer = h.Layer, Mask = h.Mask, Team = h.Team, Id = h.Id,
                };
            }
        }
    }

    private void TestHitbox(Entity entity, in Hitbox h, Window window)
    {
        var attacker = h.Owner == default ? entity : h.Owner;
        var shape = h.Shape.ToWorld(WorldTransforms.WorldOf(entity));
        for (var k = 0; k < _hurtCount; k++)
        {
            ref readonly var hurt = ref _hurt[k];
            if (hurt.Owner == attacker || (h.Mask & hurt.Layer) == 0 || (hurt.Mask & h.Layer) == 0) continue;
            if (!FriendlyFire && h.Team != 0 && h.Team == hurt.Team) continue;
            if (window.Victims.Contains(hurt.Owner)) continue;
            if (!CombatOverlap.Test(shape, hurt.Shape, out var point)) continue;
            window.Victims.Add(hurt.Owner);
            if (_eventCount == _events.Length) Array.Resize(ref _events, _events.Length * 2);
            _events[_eventCount++] = new HitEvent(attacker, hurt.Owner, entity, hurt.Entity, h.Id, hurt.Id, point, window.Count);
        }
    }

    private Window WindowOf(Entity entity)
    {
        if (_windows.TryGetValue(entity.Id, out var window))
        {
            if (window.Entity == entity) return window;
            window.Entity = entity; // the id was reused: a fresh hitbox
            window.WasActive = false;
            window.Activations = 0;
            window.Count = 0;
            window.Victims.Clear();
            return window;
        }
        window = new Window { Entity = entity };
        _windows.Add(entity.Id, window);
        return window;
    }

    private void SweepWindows()
    {
        if (_windows.Count <= _hitboxes.Count) return;
        _stale.Clear();
        foreach (var (id, window) in _windows)
            if (window.Seen != _step) _stale.Add(id);
        foreach (var id in _stale) _windows.Remove(id);
    }

    private void RaiseEvents()
    {
        if (_eventCount == 0 || Scripts is not { Running: true } runner || runner.EntityCount == 0) return;
        for (var i = 0; i < _eventCount; i++)
        {
            ref readonly var e = ref _events[i];
            if (e.Attacker.IsAlive) runner.Raise(e.Attacker, in e);
            if (e.Victim.IsAlive) runner.Raise(e.Victim, in e);
            if (e.Hitbox != e.Attacker && e.Hitbox.IsAlive) runner.Raise(e.Hitbox, in e);
            if (e.Hurtbox != e.Victim && e.Hurtbox.IsAlive) runner.Raise(e.Hurtbox, in e);
        }
    }
}

/// <summary>Runs <see cref="Hitboxes.Step"/> once per fixed step.</summary>
internal sealed class HitboxSystem(Hitboxes hitboxes, Resources resources) : GameSystem
{
    protected override void OnUpdate()
    {
        // ScriptsPlugin may come after this plugin: look it up until found (one dictionary lookup per step without it).
        if (hitboxes.Scripts == null && resources.TryGet<ScriptRunner>(out var runner)) hitboxes.Scripts = runner;
        hitboxes.Step();
    }
}

/// <summary>
/// Time freeze for impact ("hit-stop"): sets <see cref="Time.Scale"/> (0 by default) for a number of real seconds, then
/// puts back the scale it found. A headless resource added by <see cref="CombatPlugin"/>; how long and when are the game's.
/// </summary>
/// <remarks>
/// Hit-stop is just <see cref="Time.Scale"/>: while it is 0 no fixed steps run and <see cref="Time.Delta"/> is 0, so
/// gameplay, physics and animation all hold, while UI (on real time) keeps going. A second <see cref="Trigger"/> during a
/// stop extends it to the later end and keeps the lower scale. Changing <see cref="Time.Scale"/> yourself during a stop
/// is overwritten when it ends.
/// </remarks>
public sealed class HitStop
{
    private readonly Time _time;
    private double _restore;

    internal HitStop(Time time) => _time = time;

    /// <summary>Real seconds left of the current stop; 0 when none.</summary>
    public float Remaining { get; private set; }

    /// <summary>Whether a stop is running.</summary>
    public bool Active => Remaining > 0;

    /// <summary>Holds time at <paramref name="scale"/> (0: frozen) for <paramref name="seconds"/> real seconds.</summary>
    public void Trigger(float seconds, float scale = 0f)
    {
        if (!(seconds > 0) || !float.IsFinite(seconds)) return;
        scale = float.IsFinite(scale) ? Math.Max(scale, 0f) : 0f;
        if (!Active)
        {
            _restore = _time.Scale;
            _time.Scale = scale;
        }
        else
        {
            _time.Scale = Math.Min(_time.Scale, scale);
        }
        Remaining = Math.Max(Remaining, seconds);
    }

    /// <summary>Ends the current stop now, restoring the time scale.</summary>
    public void Cancel()
    {
        if (!Active) return;
        Remaining = 0;
        _time.Scale = _restore;
    }

    /// <summary>Counts the stop down by real time; called once per frame by the plugin's system.</summary>
    public void Update(float realDelta)
    {
        if (!Active) return;
        Remaining -= Math.Max(realDelta, 0f);
        if (Remaining > 0) return;
        Remaining = 0;
        _time.Scale = _restore;
    }
}

/// <summary>Counts hit stop down in real time.</summary>
internal sealed class HitStopSystem(HitStop stop) : GameSystem
{
    protected override void OnUpdate() => stop.Update((float)App.Time.RealDelta);
}

/// <summary>Settings for <see cref="CombatPlugin"/>.</summary>
public sealed class CombatConfig
{
    /// <summary>Where in <see cref="Phase.FixedUpdate"/> the overlap test runs. <see cref="SystemOrder.Late"/> by default: after gameplay and physics moved things.</summary>
    public int StepOrder { get; set; } = SystemOrder.Late;
}

/// <summary>
/// Adds hitboxes and hurtboxes (<see cref="Hitboxes"/>, a fixed-step overlap test) and <see cref="HitStop"/>. Headless,
/// for clients and servers alike; opt-in.
/// </summary>
public sealed class CombatPlugin(CombatConfig? config = null) : IPlugin
{
    /// <summary>Adds the plugin with default settings.</summary>
    public CombatPlugin() : this(null) { }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<Hitboxes>()) throw new InvalidOperationException("CombatPlugin was already added.");
        var hitboxes = app.Resources.Insert(new Hitboxes(app.World));
        var stop = app.Resources.Insert(new HitStop(app.Time));
        app.AddSystem(Phase.FixedUpdate, new HitboxSystem(hitboxes, app.Resources), (config ?? new CombatConfig()).StepOrder);
        app.AddSystem(Phase.First, new HitStopSystem(stop), SystemOrder.Engine + 50);
    }
}
