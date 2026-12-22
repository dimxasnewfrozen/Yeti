using System.Numerics;
using Yeti;
using Yeti.Animation;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Wildwood;

/// <summary>
/// The hunter, one fixed step at a time: runs or walks where <see cref="HunterInput"/> points and turns that way; with
/// the bow raised it slows down, faces the aim and draws while Draw is held; letting go of a draw past
/// <see cref="HuntTuning.MinDraw"/> looses an arrow (the arrow prefab, spawned at the bow along the aim). Writes the
/// animation graph's <c>speed</c>, <c>aim</c> and <c>draw</c>, and fires <c>shoot</c>. The hunter stands still once the
/// creature is down.
/// </summary>
public sealed class HunterSystem(HuntState hunt, PhysicsWorld3D physics) : QuerySystem<Transform3D, Hunter, HunterInput>
{
    private SceneHandle _arrowPrefab;
    private string? _arrowPath;

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                Step(chunk.Entities[i], ref chunk.Span1[i], ref chunk.Span2[i], ref chunk.Span3[i]);
    }

    private void Step(Entity entity, ref Transform3D transform, ref Hunter hunter, ref HunterInput input)
    {
        var tuning = hunt.Tuning;
        var free = hunt.Phase is HuntPhase.Tracking or HuntPhase.Stalking;
        entity.TryGet<CharacterControllerState3D>(out var before);

        // The bow: raise, draw, loose.
        var wasDrawn = hunter.Draw;
        hunter.Aiming = free && input.Aim;
        hunter.AimYaw = input.AimYaw;
        hunter.AimPitch = Math.Clamp(input.AimPitch, -1.2f, 1.2f);
        if (hunter.Aiming && input.Draw) hunter.Draw = MathF.Min(1f, hunter.Draw + Delta / MathF.Max(0.05f, tuning.DrawSeconds));
        else
        {
            if (hunter.Aiming && wasDrawn >= tuning.MinDraw) Loose(entity, ref hunter, wasDrawn, tuning);
            hunter.Draw = 0f;
        }

        // Moving: slower with the bow up.
        var move = free ? input.Move : Vector2.Zero;
        if (move.LengthSquared() > 1f) move = Vector2.Normalize(move);
        var speed = hunter.Aiming ? tuning.AimMoveSpeed : input.Walk ? tuning.WalkSpeed : tuning.RunSpeed;
        var want = new Vector3(move.X, 0, move.Y) * speed;
        var ground = hunter.Velocity with { Y = 0 };
        var change = want - ground;
        var maxChange = tuning.Acceleration * Delta;
        if (change.Length() > maxChange) change *= maxChange / change.Length();
        ground += change;
        var vy = before.IsGrounded ? 0f : MathF.Max(hunter.Velocity.Y - tuning.Gravity * Delta, -30f);
        physics.Move(entity, new Vector3(ground.X, vy, ground.Z) * Delta);
        entity.TryGet<CharacterControllerState3D>(out var after);
        hunter.Velocity = new Vector3(ground.X, after.IsGrounded ? 0f : vy, ground.Z);

        // Facing: the aim while the bow is up, else the way it goes.
        var facing = hunter.Aiming ? hunter.AimYaw : want.LengthSquared() > 0.01f ? MathF.Atan2(want.X, want.Z) : float.NaN;
        if (!float.IsNaN(facing))
            transform.Rotation = Quaternion.Slerp(transform.Rotation, Placement.LocalYaw(entity, facing), 1f - MathF.Exp(-tuning.TurnRate * Delta));

        if (entity.Has<AnimationParameters>())
        {
            ref var anim = ref entity.Get<AnimationParameters>();
            anim.SetFloat("speed", ((after.Velocity - after.PlatformVelocity) with { Y = 0 }).Length());
            anim.SetBool("aim", hunter.Aiming);
            anim.SetFloat("draw", hunter.Draw);
        }
        if (entity.WorldPosition().Y < -100f) hunter.Velocity = Vector3.Zero;
    }

    /// <summary>Spawns an arrow at the bow, along the aim, as fast as the draw allows.</summary>
    private void Loose(Entity entity, ref Hunter hunter, float draw, HuntTuning tuning)
    {
        var scenes = Resources.Get<Scenes>();
        if (!_arrowPrefab.IsValid || _arrowPath != tuning.ArrowPrefab)
        {
            _arrowPath = tuning.ArrowPrefab;
            _arrowPrefab = scenes.Load(tuning.ArrowPrefab);
        }
        var power = 0.5f + 0.5f * Math.Clamp((draw - tuning.MinDraw) / MathF.Max(0.01f, 1f - tuning.MinDraw), 0f, 1f);
        var direction = Placement.Direction(hunter.AimYaw, hunter.AimPitch);
        var yaw = Quaternion.CreateFromYawPitchRoll(hunter.AimYaw, 0, 0);
        var origin = entity.WorldPosition() + Vector3.Transform(tuning.ArrowOrigin, yaw);
        var arrow = scenes.Spawn(_arrowPrefab, World);
        arrow.Teleport(new Transform3D(origin, ArrowSystem.Orientation(direction)));
        var state = arrow.TryGet<Arrow>(out var a) ? a : default;
        state.Velocity = direction * tuning.ArrowSpeed * power;
        state.Gravity = tuning.ArrowGravity;
        state.Damage = tuning.ArrowDamage * power;
        state.Life = tuning.ArrowLife;
        state.Stuck = false;
        if (arrow.Has<Arrow>()) arrow.Get<Arrow>() = state;
        else arrow.Add(state);
        hunter.Shots++;
        entity.SetAnimationTrigger("shoot");
        hunt.Add(HuntEventKind.Shot, origin, arrow);
    }
}

/// <summary>
/// Arrows: fly under gravity, sweep each step's segment against the creature's body capsule and against the world
/// (terrain, trees, props), and stick where they land. A hit takes the arrow's damage off the creature's health.
/// </summary>
public sealed class ArrowSystem(HuntState hunt, PhysicsWorld3D physics) : QuerySystem<Transform3D, Arrow>
{
    /// <summary>The rotation that turns an arrow's model (pointing along +Y) along <paramref name="direction"/>.</summary>
    public static Quaternion Orientation(Vector3 direction)
    {
        var d = Vector3.Normalize(direction);
        var axis = Vector3.Cross(Vector3.UnitY, d);
        var dot = Math.Clamp(Vector3.Dot(Vector3.UnitY, d), -1f, 1f);
        return axis.LengthSquared() < 1e-8f ? (dot > 0 ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI))
            : Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(dot));
    }

    private readonly List<Entity> _remove = [];

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref var arrow = ref chunk.Span2[i];
                arrow.Life -= Delta;
                if (arrow.Life <= 0f)
                {
                    _remove.Add(entity);
                    continue;
                }
                if (arrow.Stuck) continue;
                ref var t = ref chunk.Span1[i];
                var from = t.Position;
                arrow.Velocity.Y -= arrow.Gravity * Delta;
                var to = from + arrow.Velocity * Delta;
                if (HitsCreature(from, to, out var creature, out var point))
                {
                    // The arrow goes in: it is gone, the creature takes the damage.
                    Hit(creature, ref arrow, point);
                    _remove.Add(entity);
                    continue;
                }
                var step = to - from;
                if (physics.Raycast(from, Vector3.Normalize(step), step.Length(), ~HuntPlugin.CharacterCategory, out var hit))
                {
                    // Stuck where it landed, a third of its length in.
                    t.Position = hit.Point - Vector3.Normalize(step) * 0.3f;
                    t.Rotation = Orientation(arrow.Velocity);
                    arrow.Velocity = Vector3.Zero;
                    arrow.Stuck = true;
                    hunt.Add(HuntEventKind.Miss, hit.Point, entity);
                    continue;
                }
                t.Position = to;
                t.Rotation = Orientation(arrow.Velocity);
            }
        foreach (var e in _remove)
            if (e.IsAlive) e.DeleteTree();
        _remove.Clear();
    }

    private void Hit(Entity creature, ref Arrow arrow, Vector3 point)
    {
        ref var health = ref creature.Get<Health>();
        if (health.Current <= 0f) return;
        health.Current = MathF.Max(0f, health.Current - arrow.Damage);
        hunt.Add(HuntEventKind.Hit, point, creature);
    }

    /// <summary>The first creature body the segment passes through, and where.</summary>
    private bool HitsCreature(Vector3 from, Vector3 to, out Entity hit, out Vector3 point)
    {
        hit = default;
        point = default;
        var best = float.MaxValue;
        foreach (var chunk in World.Query<Creature, Health>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var c = ref chunk.Span1[i];
                if (chunk.Span2[i].Current <= 0f) continue;
                var e = chunk.Entities[i];
                var feet = e.WorldPosition();
                var forward = Placement.Direction(Placement.WorldYaw(e), 0f);
                var center = feet + new Vector3(0, c.BodyHeight, 0);
                var a = center - forward * (c.BodyLength * 0.5f);
                var b = center + forward * (c.BodyLength * 0.5f);
                var (s, d) = SegmentDistance(from, to, a, b);
                if (d > c.BodyRadius || s >= best) continue;
                best = s;
                hit = e;
                point = Vector3.Lerp(from, to, s);
            }
        return hit.IsAlive;
    }

    /// <summary>The closest approach of segments PQ and AB: the fraction along PQ and the distance.</summary>
    public static (float S, float Distance) SegmentDistance(Vector3 p, Vector3 q, Vector3 a, Vector3 b)
    {
        Vector3 d1 = q - p, d2 = b - a, r = p - a;
        float aa = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
        float s, t;
        if (aa <= 1e-9f)
        {
            s = 0f;
            t = Math.Clamp(f / e, 0f, 1f);
        }
        else
        {
            var c = Vector3.Dot(d1, r);
            var bb = Vector3.Dot(d1, d2);
            var denom = aa * e - bb * bb;
            s = denom > 1e-9f ? Math.Clamp((bb * f - c * e) / denom, 0f, 1f) : 0f;
            t = (bb * s + f) / e;
            if (t < 0f)
            {
                t = 0f;
                s = Math.Clamp(-c / aa, 0f, 1f);
            }
            else if (t > 1f)
            {
                t = 1f;
                s = Math.Clamp((bb - c) / aa, 0f, 1f);
            }
        }
        return (s, Vector3.Distance(p + d1 * s, a + d2 * t));
    }
}
