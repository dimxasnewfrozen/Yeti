using System.Numerics;
using Yeti;
using Yeti.Animation;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Wildwood;

/// <summary>
/// The creature, one fixed step at a time. Calm, it walks its route (the level's <see cref="RoutePoint"/> chain) and
/// grazes at the stops. A hunter running within <see cref="Creature.HearingDistance"/>, or any hunter within
/// <see cref="Creature.NoticeDistance"/>, makes it alert; if the hunter is still close when that passes, it bolts and
/// gallops along the route for <see cref="Creature.FleeSeconds"/>. At 0 health it falls. It walks on the terrain
/// (<see cref="TerrainQueries"/>), so it needs no navmesh. Writes the animation graph's <c>speed</c>, <c>graze</c>,
/// <c>alert</c> and <c>down</c>.
/// </summary>
public sealed class CreatureSystem(HuntState hunt) : QuerySystem<Transform3D, Creature, Health>
{
    /// <summary>How close (m) counts as reaching a route point.</summary>
    public const float ArriveDistance = 0.8f;

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var terrain = Resources.Get<TerrainQueries>();
        var hunter = hunt.Hunter;
        var hunterAt = hunter.IsAlive ? hunter.WorldPosition() : new Vector3(float.MaxValue);
        var running = hunter.IsAlive && hunter.TryGet<Hunter>(out var h) && !h.Aiming
            && (h.Velocity with { Y = 0 }).Length() > (hunt.Tuning.WalkSpeed + hunt.Tuning.RunSpeed) * 0.5f;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                Step(chunk.Entities[i], ref chunk.Span1[i], ref chunk.Span2[i], chunk.Span3[i], terrain, hunterAt, running);
    }

    private void Step(Entity entity, ref Transform3D transform, ref Creature c, Health health, TerrainQueries terrain, Vector3 hunterAt, bool running)
    {
        var at = entity.WorldPosition();
        if (health.Current <= 0f)
        {
            if (c.Mood != CreatureMood.Down)
            {
                c.Mood = CreatureMood.Down;
                (c.Speed, c.Timer) = (0f, 0f);
                hunt.Add(HuntEventKind.Fell, at, entity);
            }
            // It tips over onto its side about its hooves, keeping its heading.
            c.Timer += Delta;
            if (c.FallRoll != 0f)
            {
                var t = Math.Clamp(c.Timer / MathF.Max(0.01f, c.FallSeconds), 0f, 1f);
                var roll = c.FallRoll * (MathF.PI / 180f) * t * t * (3f - 2f * t);
                transform.Rotation = Placement.LocalRotation(entity, Quaternion.CreateFromYawPitchRoll(Placement.WorldYaw(entity), 0f, roll));
            }
            Animate(entity, c, grazing: false);
            return;
        }

        var toHunter = (hunterAt - at) with { Y = 0 };
        var hunterDistance = toHunter.Length();
        var noticed = hunterDistance < c.NoticeDistance || (running && hunterDistance < c.HearingDistance);
        c.Timer += Delta;
        var grazing = false;
        var facing = float.NaN;
        switch (c.Mood)
        {
            case CreatureMood.Calm:
                if (noticed)
                {
                    c.Mood = CreatureMood.Alert;
                    c.Timer = 0f;
                    break;
                }
                FollowRoute(ref c, at, wait: true, ref grazing, ref facing, c.WalkSpeed);
                break;
            case CreatureMood.Alert:
                c.Speed = 0f;
                facing = MathF.Atan2(toHunter.X, toHunter.Z);
                if (c.Timer < c.AlertSeconds) break;
                c.Mood = noticed ? CreatureMood.Fleeing : CreatureMood.Calm;
                c.Timer = 0f;
                if (noticed) hunt.Add(HuntEventKind.Startled, at, entity);
                break;
            case CreatureMood.Fleeing:
                FollowRoute(ref c, at, wait: false, ref grazing, ref facing, c.GallopSpeed);
                if (c.Timer >= c.FleeSeconds)
                {
                    c.Mood = CreatureMood.Calm;
                    c.Timer = 0f;
                }
                break;
        }

        // Move along its facing, on the ground.
        if (!float.IsNaN(facing))
            transform.Rotation = Quaternion.Slerp(transform.Rotation, Placement.LocalYaw(entity, facing), 1f - MathF.Exp(-c.TurnRate * Delta));
        if (c.Speed > 0f)
        {
            var next = at + Placement.Direction(Placement.WorldYaw(entity), 0f) * c.Speed * Delta;
            if (terrain.SampleHeight(next, out var ground)) next.Y = ground;
            transform.Position = Placement.ToLocal(entity, next);
        }
        Animate(entity, c, grazing);
    }

    /// <summary>Walks to the current route point; at a point, waits (grazing if it says so) and then takes the next.</summary>
    private void FollowRoute(ref Creature c, Vector3 at, bool wait, ref bool grazing, ref float facing, float speed)
    {
        if (!c.Target.IsAlive || !c.Target.TryGet<RoutePoint>(out var point))
        {
            c.Speed = 0f;
            return;
        }
        var to = (c.Target.WorldPosition() - at) with { Y = 0 };
        if (to.Length() > ArriveDistance)
        {
            c.Speed = speed;
            facing = MathF.Atan2(to.X, to.Z);
            if (wait) c.Timer = 0f; // calm, the wait at the next stop starts on arrival
            return;
        }
        c.Speed = 0f;
        if (wait && point.Wait > 0f && c.Timer < point.Wait)
        {
            grazing = point.Graze;
            return;
        }
        if (point.Next.IsAlive) c.Target = point.Next;
    }

    private static void Animate(Entity entity, Creature c, bool grazing)
    {
        if (!entity.Has<AnimationParameters>()) return;
        ref var anim = ref entity.Get<AnimationParameters>();
        anim.SetFloat("speed", c.Speed);
        anim.SetBool("graze", grazing);
        anim.SetBool("alert", c.Mood == CreatureMood.Alert);
        anim.SetBool("down", c.Mood == CreatureMood.Down);
    }
}
