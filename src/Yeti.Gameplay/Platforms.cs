using System.Numerics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>
/// A path through the level: its children, in order, are the points. Patrols (<c>PatrolChase</c>) and
/// <see cref="MovingPlatform"/>s follow it. Move the children in the view to shape it.
/// </summary>
[SceneName("yeti.gameplay.route")]
public struct Route : IComponent
{
    /// <summary>On: after the last point comes the first. Off: back the way it came.</summary>
    public bool Loops;

    /// <summary>A route that loops.</summary>
    public Route() => Loops = true;

    /// <summary>How many points <paramref name="route"/> has; 0 when it isn't alive.</summary>
    public static int CountOf(Entity route) => route.IsAlive ? route.ChildCount : 0;

    /// <summary>Point <paramref name="index"/> of <paramref name="route"/>, in world space.</summary>
    public static Vector3 PointOf(Entity route, int index) => route.Children[index].WorldPosition();

    /// <summary>The point after <paramref name="index"/>, and which way it goes on (<paramref name="step"/> is 1 or -1).</summary>
    public static int Next(Entity route, int index, ref int step) =>
        Next(CountOf(route), !route.IsAlive || !route.TryGet<Route>(out var r) || r.Loops, index, ref step);

    internal static int Next(int count, bool loops, int index, ref int step)
    {
        if (count < 2) return 0;
        if (step == 0) step = 1;
        if (loops)
        {
            step = 1;
            return (index + 1) % count;
        }
        if (index + step < 0 || index + step >= count) step = -step;
        return index + step;
    }
}

/// <summary>When a <see cref="MovingPlatform"/> moves.</summary>
public enum PlatformMoves
{
    /// <summary>All the time, back and forth.</summary>
    Always,

    /// <summary>Like a lift: when somebody steps on it, to its next stop. Left alone, it goes back.</summary>
    WhenSteppedOn,

    /// <summary>One stop at a time, when a script or an event says so (<see cref="MovingPlatform.Go"/>).</summary>
    Told,
}

/// <summary>
/// Moves an object between stops, with whoever stands on it: a lift, a ferry, a crusher. The stops are where it is placed and
/// <see cref="Travel"/> away from there, or the points of a <see cref="Route"/>.
/// </summary>
/// <remarks>Announces <see cref="PlatformArrived"/>. To be stood on, it needs a collider and a kinematic body.</remarks>
[SceneName("yeti.gameplay.moving-platform")]
public struct MovingPlatform : IComponent
{
    /// <summary>Whether it moves.</summary>
    public bool Enabled;

    /// <summary>When it moves: always, when somebody steps on it, or when it is told to.</summary>
    public PlatformMoves Moves;

    /// <summary>How far away its other stop is.</summary>
    public Vector3 Travel;

    /// <summary>An object with a <see cref="Route"/>, whose points are its stops instead.</summary>
    public Entity Route;

    /// <summary>How fast it moves, in units per second. 2 by default.</summary>
    [Range(0, SoftMax = 20)]
    public float Speed;

    /// <summary>Seconds it waits at each stop.</summary>
    [Range(0, SoftMax = 10), Unit(FieldUnit.Seconds)]
    public float Wait;

    /// <summary>Back and forth, 4 up, at 2 per second, waiting a second at each end.</summary>
    public MovingPlatform()
    {
        Enabled = true;
        Travel = new Vector3(0, 4, 0);
        Speed = 2f;
        Wait = 1f;
    }

    /// <summary>Sends a platform to its next stop from code. False when it isn't one, or its scene hasn't run a step yet.</summary>
    public static bool Go(Entity platform)
    {
        if (!platform.IsAlive || !platform.Has<MovingPlatformState>()) return false;
        platform.Get<MovingPlatformState>().Told = true;
        return true;
    }
}

/// <summary>Where a <see cref="MovingPlatform"/> is on its way. Added by itself.</summary>
[SceneName("yeti.gameplay.moving-platform-state")]
public struct MovingPlatformState : IComponent
{
    /// <summary>Where it was placed, relative to its parent.</summary>
    public Vector3 Start;

    /// <summary>The stop it is at or on its way to.</summary>
    public int Stop;

    /// <summary>1 or -1: which way it goes through the stops.</summary>
    public int Step;

    /// <summary>Whether it is moving.</summary>
    public bool Moving;

    /// <summary>Whether it was told to go on (<see cref="MovingPlatform.Go"/>).</summary>
    public bool Told;

    /// <summary>Seconds it has been at its stop, or empty there.</summary>
    [Unit(FieldUnit.Seconds)]
    public float Waited;

    /// <summary>Whether somebody stands on it. The movers set it each step.</summary>
    [Transient] public bool Ridden;

    /// <summary>Whether somebody stood on it the step before.</summary>
    [Transient] public bool WasRidden;
}

/// <summary>A platform reached a stop.</summary>
/// <param name="Subject">The platform.</param>
/// <param name="Stop">Which: 0 is where it was placed, or the route's first point.</param>
public readonly record struct PlatformArrived(Entity Subject, int Stop) : IGameplayEvent
{
    /// <inheritdoc />
    public Entity Other => default;
}

/// <summary>Moves <see cref="MovingPlatform"/>s, before the physics step.</summary>
internal sealed class PlatformSystem(GameplayEvents events) : QuerySystem<MovingPlatform, MovingPlatformState>
{
    private readonly List<Entity> _new = [];
    private Query<MovingPlatform> _fresh = null!;

    protected override void OnAttach() => _fresh = World.Query<MovingPlatform>().Without<MovingPlatformState>();

    protected override void OnUpdate()
    {
        if (_fresh.Count > 0)
        {
            foreach (var chunk in _fresh.Chunks)
                foreach (var entity in chunk.Entities) _new.Add(entity);
            foreach (var entity in _new) entity.Add(new MovingPlatformState { Start = Position(entity), Step = 1 });
            _new.Clear();
        }
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var state = ref chunk.Span2[i];
                if (chunk.Span1[i].Enabled) Step(chunk.Entities[i], chunk.Span1[i], ref state);
                state.WasRidden = state.Ridden;
                state.Ridden = false; // the movers say so again this step
            }
    }

    private void Step(Entity entity, in MovingPlatform platform, ref MovingPlatformState state)
    {
        var stops = Route.CountOf(platform.Route);
        var onRoute = stops > 0;
        if (!onRoute) stops = 2;
        if (!state.Moving)
        {
            state.Waited = platform.Moves == PlatformMoves.WhenSteppedOn && state.Ridden ? 0f : state.Waited + Delta;
            var go = platform.Moves switch
            {
                PlatformMoves.Always => state.Waited >= platform.Wait,
                PlatformMoves.WhenSteppedOn => state.Ridden && !state.WasRidden,
                _ => state.Told,
            };
            var back = platform.Moves == PlatformMoves.WhenSteppedOn && !go && !state.Ridden && state.Stop != 0 && state.Waited >= platform.Wait;
            if (!go && !back) return;
            var step = state.Step;
            state.Stop = back ? 0 : Route.Next(stops, onRoute && (!platform.Route.TryGet<Route>(out var route) || route.Loops), state.Stop, ref step);
            state.Step = back ? 1 : step;
            state.Moving = true;
            state.Told = false;
        }
        var target = onRoute ? ToLocal(entity, Route.PointOf(platform.Route, Math.Min(state.Stop, stops - 1))) : state.Start + (state.Stop == 0 ? Vector3.Zero : platform.Travel);
        var at = Position(entity);
        var way = target - at;
        var length = way.Length();
        var move = platform.Speed * Delta;
        if (length > move)
        {
            SetPosition(entity, at + way * (move / length));
            return;
        }
        SetPosition(entity, target);
        state.Moving = false;
        state.Waited = 0f;
        events.Raise(new PlatformArrived(entity, state.Stop));
    }

    private static Vector3 Position(Entity entity) =>
        entity.TryGet<Transform3D>(out var t3) ? t3.Position : entity.TryGet<Transform2D>(out var t2) ? new Vector3(t2.Position, 0) : Vector3.Zero;

    private static void SetPosition(Entity entity, Vector3 position)
    {
        if (entity.Has<Transform3D>()) entity.Get<Transform3D>().Position = position;
        else if (entity.Has<Transform2D>()) entity.Get<Transform2D>().Position = new Vector2(position.X, position.Y);
    }

    private static Vector3 ToLocal(Entity entity, Vector3 world) =>
        entity.Parent.IsAlive && Matrix4x4.Invert(entity.ParentWorldMatrix(), out var inverse) ? Vector3.Transform(world, inverse) : world;
}
