using System.Numerics;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Yeti.Interaction;

/// <summary>
/// Something a character can use: a door, a chest, an NPC to talk to. <see cref="InteractionFinder"/> picks the best one
/// in reach of an interactor; what using it does is the game's (handle <see cref="InteractEvent"/>).
/// </summary>
/// <remarks><c>new Interactable()</c> is enabled, reachable within 2 units, with priority 0.</remarks>
[SceneName("yeti.interactable")]
public struct Interactable : IComponent
{
    /// <summary>The prompt's text key (e.g. <c>"prompt.open_door"</c>) for the game's UI and localization; optional.</summary>
    public string? Prompt;

    /// <summary>How close (from the interactor's point to <see cref="Offset"/>) it can be used from. 2 by default.</summary>
    public float Radius;

    /// <summary>Among those in reach, higher priorities win before distance counts. 0 by default.</summary>
    public int Priority;

    /// <summary>Whether it can be used now. True by default.</summary>
    public bool Enabled;

    /// <summary>The point it is used at, in its entity's space (a door's handle). Zero by default.</summary>
    public Vector3 Offset;

    /// <summary>Enabled, radius 2, priority 0.</summary>
    public Interactable()
    {
        Radius = 2f;
        Enabled = true;
    }

    /// <summary>An interactable with a prompt key, a radius and a priority.</summary>
    public Interactable(string? prompt, float radius = 2f, int priority = 0) : this()
    {
        Prompt = prompt;
        Radius = radius;
        Priority = priority;
    }
}

/// <summary>An interactor used an interactable (<see cref="InteractionFinder.Interact(Entity)"/>).</summary>
public readonly struct InteractEvent
{
    /// <summary>Creates an event.</summary>
    public InteractEvent(Entity interactor, Entity target)
    {
        Interactor = interactor;
        Target = target;
    }

    /// <summary>Who interacted.</summary>
    public Entity Interactor { get; }

    /// <summary>The entity with the <see cref="Interactable"/>.</summary>
    public Entity Target { get; }

    /// <inheritdoc />
    public override string ToString() => $"InteractEvent({Interactor} -> {Target})";
}

/// <summary>
/// Whether nothing blocks the view from <paramref name="from"/> to <paramref name="to"/>, where <paramref name="target"/>
/// is (e.g. a physics raycast that hits nothing, or hits the target).
/// </summary>
public delegate bool LineOfSightTest(Vector3 from, Vector3 to, Entity target);

/// <summary>
/// Finds the interactable an interactor would use, and raises <see cref="InteractEvent"/>s. A headless resource added by
/// <see cref="InteractionPlugin"/>; prompts and what an interaction does are the game's.
/// </summary>
/// <remarks>
/// <para><b>Choosing:</b> an <see cref="Interactable"/> is a candidate when it is enabled, within its
/// <see cref="Interactable.Radius"/> (and <see cref="MaxDistance"/>, if set) of the interactor's point (its position plus
/// <see cref="EyeOffset"/> turned with it), and within <see cref="FacingAngle"/> of the interactor's
/// <see cref="Forward"/>. The best has the highest <see cref="Interactable.Priority"/>, then the lowest score: the
/// distance plus <see cref="AngleWeight"/> × the angle off forward (radians). With <see cref="RequireLineOfSight"/>,
/// candidates are tried best first until one passes <see cref="LineOfSight"/>.</para>
/// <para>Positions come from the entities' current world transforms, so it works in any phase; call it from
/// <see cref="Phase.FixedUpdate"/> for gameplay. Allocation-free once warm.</para>
/// </remarks>
public sealed class InteractionFinder
{
    private struct Candidate
    {
        public Entity Entity;
        public Vector3 Point;
        public int Priority;
        public float Score;
    }

    private readonly Query<Interactable> _query;
    private Candidate[] _candidates = new Candidate[16];
    private InteractEvent[] _events = new InteractEvent[4];
    private int _eventCount;

    internal InteractionFinder(World world) => _query = world.Query<Interactable>();

    /// <summary>The interactor's facing in its own space. +Z (glTF's forward) by default.</summary>
    public Vector3 Forward { get; set; } = Vector3.UnitZ;

    /// <summary>
    /// The widest angle (degrees) between the interactor's forward and an interactable that still counts. 180 (the
    /// default) accepts everything around it.
    /// </summary>
    public float FacingAngle { get; set; } = 180f;

    /// <summary>Units of distance one radian off forward costs when ranking candidates. 0 by default: the nearest wins.</summary>
    public float AngleWeight { get; set; }

    /// <summary>An overall reach limit on top of each interactable's radius; 0 (default) means none.</summary>
    public float MaxDistance { get; set; }

    /// <summary>Where the interactor looks from, in its own space (eye height). Zero by default.</summary>
    public Vector3 EyeOffset { get; set; }

    /// <summary>Whether candidates must pass <see cref="LineOfSight"/>. False by default.</summary>
    public bool RequireLineOfSight { get; set; }

    /// <summary>The visibility test for <see cref="RequireLineOfSight"/>; typically a physics raycast. Null passes everything.</summary>
    public LineOfSightTest? LineOfSight { get; set; }

    /// <summary>Where events also go; found by the plugin's system when the app has scripts.</summary>
    internal ScriptRunner? Scripts { get; set; }

    /// <summary>This fixed step's interactions (cleared at the start of each fixed step). Copy what you keep.</summary>
    public ReadOnlySpan<InteractEvent> Events => _events.AsSpan(0, _eventCount);

    /// <summary>The best interactable for <paramref name="interactor"/> now, or false.</summary>
    public bool TryFind(Entity interactor, out Entity target)
    {
        target = default;
        if (!interactor.IsAlive) return false;
        var m = WorldOf(interactor);
        var eye = Vector3.Transform(EyeOffset, m);
        var forward = Vector3.TransformNormal(Forward, m);
        var forwardLength = forward.Length();
        forward = forwardLength > 1e-6f ? forward / forwardLength : Vector3.Zero;
        var cosLimit = FacingAngle >= 180f ? -2f : MathF.Cos(Math.Clamp(FacingAngle, 0f, 180f) * (MathF.PI / 180f));
        var count = 0;
        foreach (var chunk in _query.Chunks)
        {
            var span = chunk.Span1;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var it = ref span[i];
                var entity = chunk.Entities[i];
                if (!it.Enabled || entity == interactor) continue;
                var point = Vector3.Transform(it.Offset, WorldOf(entity));
                var to = point - eye;
                var distance = to.Length();
                if (distance > it.Radius || MaxDistance > 0 && distance > MaxDistance) continue;
                var cos = distance > 1e-6f && forward != Vector3.Zero ? Vector3.Dot(to / distance, forward) : 1f;
                if (cos < cosLimit) continue;
                if (count == _candidates.Length) Array.Resize(ref _candidates, count * 2);
                _candidates[count++] = new Candidate
                {
                    Entity = entity, Point = point, Priority = it.Priority,
                    Score = distance + AngleWeight * MathF.Acos(Math.Clamp(cos, -1f, 1f)),
                };
            }
        }
        // Best first; with line of sight, the first visible one. Few candidates: selection without sorting.
        for (var tries = 0; tries < count; tries++)
        {
            var best = -1;
            for (var i = 0; i < count; i++)
            {
                if (_candidates[i].Entity == default) continue;
                if (best < 0 || Better(_candidates[i], _candidates[best])) best = i;
            }
            if (best < 0) break;
            var c = _candidates[best];
            if (!RequireLineOfSight || LineOfSight == null || LineOfSight(eye, c.Point, c.Entity))
            {
                target = c.Entity;
                return true;
            }
            _candidates[best].Entity = default; // blocked: try the next
        }
        return false;
    }

    private static bool Better(in Candidate a, in Candidate b) => a.Priority != b.Priority ? a.Priority > b.Priority : a.Score < b.Score;

    /// <summary>The <see cref="Interactable"/> component of what <see cref="TryFind(Entity, out Entity)"/> picks, e.g. for its prompt; false if none.</summary>
    public bool TryFind(Entity interactor, out Entity target, out Interactable interactable)
    {
        interactable = default;
        if (!TryFind(interactor, out target)) return false;
        interactable = target.Get<Interactable>();
        return true;
    }

    /// <summary>Uses the best interactable for <paramref name="interactor"/> (see <see cref="TryFind(Entity, out Entity)"/>); false if there is none.</summary>
    public bool Interact(Entity interactor)
    {
        if (!TryFind(interactor, out var target)) return false;
        Interact(interactor, target);
        return true;
    }

    /// <summary>
    /// Raises an <see cref="InteractEvent"/> for <paramref name="target"/>, without checking reach: into
    /// <see cref="Events"/> and to the scripts of the target and the interactor (<c>IScriptHandler&lt;InteractEvent&gt;</c>).
    /// </summary>
    public void Interact(Entity interactor, Entity target)
    {
        var e = new InteractEvent(interactor, target);
        if (_eventCount == _events.Length) Array.Resize(ref _events, _events.Length * 2);
        _events[_eventCount++] = e;
        if (Scripts is not { Running: true } runner || runner.EntityCount == 0) return;
        if (target.IsAlive) runner.Raise(target, in e);
        if (interactor.IsAlive && interactor != target) runner.Raise(interactor, in e);
    }

    /// <summary>Clears <see cref="Events"/>; the plugin's system calls it at the start of each fixed step.</summary>
    public void ClearEvents() => _eventCount = 0;

    private static Matrix4x4 WorldOf(Entity entity) =>
        entity.Has<Transform3D>() || entity.Has<Transform2D>() ? entity.ComputeWorldMatrix()
        : entity.TryGet<WorldMatrix>(out var world) ? world.Value : Matrix4x4.Identity;
}

/// <summary>Clears interaction events at the start of each fixed step and finds the script runner.</summary>
internal sealed class InteractionEventsSystem(InteractionFinder finder, Resources resources) : GameSystem
{
    protected override void OnUpdate()
    {
        if (finder.Scripts == null && resources.TryGet<ScriptRunner>(out var runner)) finder.Scripts = runner;
        finder.ClearEvents();
    }
}

/// <summary>Adds the <see cref="InteractionFinder"/> resource. Headless and opt-in.</summary>
public sealed class InteractionPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<InteractionFinder>()) throw new InvalidOperationException("InteractionPlugin was already added.");
        var finder = app.Resources.Insert(new InteractionFinder(app.World));
        app.AddSystem(Phase.FixedUpdate, new InteractionEventsSystem(finder, app.Resources), SystemOrder.Engine + 10);
    }
}
