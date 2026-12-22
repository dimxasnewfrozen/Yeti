using System.Numerics;
using Yeti;
using Yeti.Transforms;

namespace Wildwood;

/// <summary>
/// The trail: the next track is the lowest unfound <see cref="Track.Order"/> in the level; the hunter finds it by coming
/// within its <see cref="Track.Radius"/>. Finding the <see cref="TrackKind.Clearing"/> (or the last track) ends the
/// tracking.
/// </summary>
public sealed class TrackSystem(HuntState hunt) : QuerySystem<Track>
{
    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var next = default(Entity);
        var order = int.MaxValue;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var track = ref chunk.Span1[i];
                if (!track.Found && track.Order < order)
                {
                    order = track.Order;
                    next = chunk.Entities[i];
                }
            }
        hunt.NextTrack = next;
        if (!next.IsAlive || !hunt.Hunter.IsAlive || hunt.Phase != HuntPhase.Tracking) return;
        ref var found = ref next.Get<Track>();
        var at = next.WorldPosition();
        if (Vector2.Distance(Flat(at), Flat(hunt.Hunter.WorldPosition())) > found.Radius) return;
        found.Found = true;
        hunt.Add(HuntEventKind.TrackFound, at, next);
        if (found.Kind == TrackKind.Clearing) hunt.Enter(HuntPhase.Stalking);
    }

    private static Vector2 Flat(Vector3 v) => new(v.X, v.Z);
}

/// <summary>
/// The hunt's pacing: from tracking to the clearing once the trail is done, to the fallen creature when it is down (the
/// camera holds on it for <see cref="HuntTuning.EndHoldSeconds"/>), then the fade and "The End".
/// </summary>
public sealed class HuntFlowSystem(HuntState hunt) : GameSystem
{
    /// <inheritdoc />
    protected override void OnUpdate()
    {
        hunt.Elapsed += Delta;
        hunt.PhaseTime += Delta;
        var tuning = hunt.Tuning;
        switch (hunt.Phase)
        {
            case HuntPhase.Tracking or HuntPhase.Stalking:
                if (hunt.Creature.IsAlive && hunt.Creature.TryGet<Health>(out var health) && health.Current <= 0f) hunt.Enter(HuntPhase.Fallen);
                else if (hunt.Phase == HuntPhase.Tracking && !hunt.NextTrack.IsAlive && hunt.Elapsed > 0.5f) hunt.Enter(HuntPhase.Stalking);
                break;
            case HuntPhase.Fallen when hunt.PhaseTime >= tuning.EndHoldSeconds:
                hunt.Enter(HuntPhase.Fading);
                break;
            case HuntPhase.Fading when hunt.PhaseTime >= tuning.FadeSeconds:
                hunt.Enter(HuntPhase.End);
                break;
        }
    }
}

/// <summary>
/// Plays the hunt by components, for the smoke flow and the tests: follows the level's <see cref="TrailPoint"/>s to the
/// next track (quietly once it is within earshot of the creature), then stalks to <see cref="HuntTuning.AutopilotShotRange"/>, aims over the arrow's drop and
/// ahead of a walking creature, draws fully and looses, and tries again if it missed. It writes
/// <see cref="HunterInput"/> as the keys would. Steps sideways when the hunter is stuck.
/// </summary>
public sealed class AutopilotSystem(HuntState hunt) : GameSystem
{
    private readonly List<(int Order, Entity Point)> _trail = [];
    private int _generation = -1, _along;
    private Vector3 _lastAt;
    private float _stuckFor, _sidestepLeft, _side = 1f;

    /// <summary>How close (m) the next track has to be for the autopilot to leave the trail points and walk to it.</summary>
    public const float TrackReach = 10f;

    /// <summary>The autopilot's current goal, for logs: what it walks to or aims at.</summary>
    public Entity Goal { get; private set; }

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var hunter = hunt.Hunter;
        if (!hunter.IsAlive || !hunter.Has<HunterInput>()) return;
        ref var input = ref hunter.Get<HunterInput>();
        var at = hunter.WorldPosition();
        var creature = hunt.Creature;
        var creatureAt = creature.IsAlive ? creature.WorldPosition() : at;
        var quiet = creature.IsAlive && creature.TryGet<Creature>(out var c) && Vector3.Distance(at, creatureAt) < c.HearingDistance + 8f;
        input.Aim = input.Draw = false;
        input.Move = Vector2.Zero;
        switch (hunt.Phase)
        {
            case HuntPhase.Tracking when hunt.NextTrack.IsAlive:
                Goal = NextOnTrail(at, hunt.NextTrack);
                WalkTo(ref input, at, Goal.WorldPosition(), quiet);
                break;
            case HuntPhase.Stalking or HuntPhase.Tracking when creature.IsAlive:
                Goal = creature;
                if (Vector3.Distance(at, creatureAt) > hunt.Tuning.AutopilotShotRange) WalkTo(ref input, at, creatureAt, quiet: true);
                else Shoot(ref input, hunter, at, creature);
                break;
        }
    }

    /// <summary>The track when it is near, else the next trail point ahead (the trail winds; tracks lie on it).</summary>
    private Entity NextOnTrail(Vector3 at, Entity track)
    {
        if (_generation != hunt.Generation)
        {
            (_generation, _along) = (hunt.Generation, 0);
            _trail.Clear();
            foreach (var chunk in World.Query<TrailPoint>().Chunks)
                for (var i = 0; i < chunk.Length; i++) _trail.Add((chunk.Span1[i].Order, chunk.Entities[i]));
            _trail.Sort(static (a, b) => a.Order.CompareTo(b.Order));
            // Start from the point nearest the hunter.
            var best = float.MaxValue;
            for (var i = 0; i < _trail.Count; i++)
                if (Flat(_trail[i].Point.WorldPosition() - at) is var d && d < best) (best, _along) = (d, i);
        }
        if (Flat(track.WorldPosition() - at) < TrackReach || _trail.Count == 0) return track;
        while (_along < _trail.Count - 1 && Flat(_trail[_along].Point.WorldPosition() - at) < 3f) _along++;
        return _trail[_along].Point;
    }

    private static float Flat(Vector3 v) => new Vector2(v.X, v.Z).Length();

    private void WalkTo(ref HunterInput input, Vector3 at, Vector3 goal, bool quiet)
    {
        var to = (goal - at) with { Y = 0 };
        if (to.LengthSquared() < 0.01f) return;
        var direction = Vector3.Normalize(to);
        // Stuck (a tree, a log): step sideways for a second, alternating sides.
        if (Vector3.Distance(at, _lastAt) < 0.4f * Delta) _stuckFor += Delta;
        else _stuckFor = 0f;
        _lastAt = at;
        if (_stuckFor > 0.6f && _sidestepLeft <= 0f)
        {
            _sidestepLeft = 1f;
            _side = -_side;
            _stuckFor = 0f;
        }
        if (_sidestepLeft > 0f)
        {
            _sidestepLeft -= Delta;
            direction = Vector3.Normalize(new Vector3(direction.Z, 0, -direction.X) * _side + direction * 0.3f);
        }
        input.Move = new Vector2(direction.X, direction.Z);
        input.Walk = quiet;
        input.AimYaw = MathF.Atan2(direction.X, direction.Z);
        input.AimPitch = 0f;
    }

    private void Shoot(ref HunterInput input, Entity hunter, Vector3 at, Entity creature)
    {
        var tuning = hunt.Tuning;
        // Wait while an arrow is still in the air.
        foreach (var chunk in World.Query<Arrow>().Chunks)
            foreach (ref var arrow in chunk.Span1)
                if (!arrow.Stuck) return;
        var c = creature.Get<Creature>();
        var origin = at + new Vector3(0, tuning.ArrowOrigin.Y, 0);
        var target = creature.WorldPosition() + new Vector3(0, c.BodyHeight, 0);
        var speed = tuning.ArrowSpeed;
        // Lead a moving creature by the flight time.
        var velocity = Placement.Direction(Placement.WorldYaw(creature), 0f) * c.Speed;
        var flight = Vector3.Distance(origin, target) / speed;
        target += velocity * flight;
        var flat = (target - origin) with { Y = 0 };
        var yaw = MathF.Atan2(flat.X, flat.Z);
        input.AimYaw = yaw;
        input.AimPitch = BallisticPitch(flat.Length(), target.Y - origin.Y, speed, tuning.ArrowGravity);
        input.Aim = true;
        var h = hunter.Get<Hunter>();
        // Face the aim before drawing, then hold to a full draw and let go.
        var turned = MathF.Abs(MathF.IEEERemainder(Placement.WorldYaw(hunter) - yaw, MathF.Tau)) < 0.08f;
        input.Draw = turned && h.Draw < 1f;
    }

    /// <summary>The low launch angle (radians) that reaches <paramref name="x"/> m out and <paramref name="y"/> m up at <paramref name="speed"/>.</summary>
    public static float BallisticPitch(float x, float y, float speed, float gravity)
    {
        var v2 = speed * speed;
        var root = v2 * v2 - gravity * (gravity * x * x + 2f * y * v2);
        if (root < 0f || x < 1e-3f) return MathF.Atan2(y, MathF.Max(x, 1e-3f)) + 0.2f;
        return MathF.Atan((v2 - MathF.Sqrt(root)) / (gravity * x));
    }
}
