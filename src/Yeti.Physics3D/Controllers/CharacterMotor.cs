// Shared by Yeti.Physics2D and Yeti.Physics3D (linked source; each package compiles its own internal copy). The 2D
// package runs it in the z = 0 plane, so one algorithm serves both.
using System.Numerics;

namespace Yeti.Physics.Controllers;

/// <summary>A blocking surface found by a shape cast, in the caller's units.</summary>
internal struct MotorHit
{
    /// <summary>How far the shape travelled along the cast direction before touching.</summary>
    public float Distance;

    /// <summary>The surface normal, unit length, pointing back against the cast (towards the controller).</summary>
    public Vector3 Normal;

    public Vector3 Point;
    public Entity Entity;
}

/// <summary>A penetration of the controller's shape into an obstacle.</summary>
internal struct MotorContact
{
    /// <summary>The direction that pushes the controller out, unit length.</summary>
    public Vector3 Normal;

    /// <summary>How deep the shapes overlap (positive).</summary>
    public float Depth;
}

/// <summary>A hit recorded during one move, for events, pushing and <c>ControllerHits</c>.</summary>
internal struct MotorRecord
{
    public Entity Entity;
    public Vector3 Point;
    public Vector3 Normal;
    public Vector3 Direction;
    public float Length;

    /// <summary>How much of the motion went into the surface and was blocked (distance along the normal).</summary>
    public float Blocked;

    public bool Below;
}

/// <summary>The collision queries a backend gives the motor. Implemented by structs, so calls don't box.</summary>
internal interface IMotorBackend
{
    /// <summary>
    /// Casts the controller's shape from <paramref name="position"/> along the unit <paramref name="direction"/> and
    /// returns the closest surface it approaches. Obstacles the shape already overlaps are skipped and reported
    /// through <see cref="OverlapSeen"/>.
    /// </summary>
    bool Sweep(Vector3 position, Vector3 direction, float distance, out MotorHit hit);

    /// <summary>Casts a ray against what the controller collides with (not itself); the surface normal of the closest hit.</summary>
    bool Raycast(Vector3 origin, Vector3 direction, float distance, out Vector3 normal);

    /// <summary>Writes the penetrations of the shape at <paramref name="position"/>; returns how many.</summary>
    int Penetrations(Vector3 position, Span<MotorContact> contacts);

    /// <summary>Set by <see cref="Sweep"/> when it skipped an overlapping obstacle; the motor clears it.</summary>
    bool OverlapSeen { get; set; }
}

/// <summary>The settings of one move, already validated.</summary>
internal struct MotorSettings
{
    public Vector3 Up;
    public float CosSlopeLimit;
    public float StepHeight;
    public float Skin;
    public float SnapDistance;
    public int MaxIterations;

    /// <summary>Where the shape's lowest point is, along <see cref="Up"/>, relative to the entity position.</summary>
    public float Bottom;

    /// <summary>Moves shorter than this are treated as zero (caller units).</summary>
    public float MinMove;

    public bool CanStep;
}

/// <summary>The parts of a move: up, sideways, down; <c>Carry</c>, before them, follows a moving platform.</summary>
internal enum MotorPhase : byte { Up, Side, Down, Carry }

/// <summary>The result of one move.</summary>
internal struct MotorResult
{
    public bool Above;
    public bool Sides;
    public bool Below;
    public bool Grounded;
    public Vector3 GroundNormal;
    public Vector3 GroundPoint;
    public Entity GroundEntity;
}

/// <summary>
/// Kinematic character movement on shape casts: depenetration, collide-and-slide with crease handling, walkable
/// slopes, steps and ground snapping. Deterministic: the same queries in the same order give the same result. Holds
/// only scratch buffers, so one instance serves every controller of a world; allocation-free after construction.
/// </summary>
internal sealed class CharacterMotor
{
    public const int MaxRecords = 16;
    private const int MaxContacts = 32;
    private const int MaxPlanes = 8;
    private const int DepenetrationPasses = 4;

    private readonly MotorContact[] _contacts = new MotorContact[MaxContacts];
    private readonly Vector3[] _planes = new Vector3[MaxPlanes];
    public readonly MotorRecord[] Records = new MotorRecord[MaxRecords];
    public int RecordCount;

    /// <summary>
    /// Moves <paramref name="position"/> by <paramref name="delta"/>. <paramref name="wasGrounded"/> enables steps
    /// and ground snapping. <paramref name="carry"/> is a platform's motion under the shape since the last move: it is
    /// swept first (sliding along what it runs into, never stepping), before depenetration, so a platform can't carry
    /// the shape through a wall and a platform rising into it isn't counted twice.
    /// </summary>
    public MotorResult Move<TBackend>(ref TBackend backend, ref Vector3 position, Vector3 delta, in MotorSettings s, bool wasGrounded,
        Vector3 carry = default)
        where TBackend : struct, IMotorBackend
    {
        RecordCount = 0;
        var result = default(MotorResult);
        backend.OverlapSeen = false;
        if (carry.LengthSquared() > s.MinMove * s.MinMove)
        {
            // Sweeps skip what the shape starts inside (the platform that rose into it), so this lifts it clear.
            Slide(ref backend, ref position, carry, MotorPhase.Carry, s, wasGrounded, ref result);
            result.Below = result.Above = result.Sides = false; // the carry's contacts aren't the move's
        }
        Depenetrate(ref backend, ref position, s);

        var up = s.Up;
        var vertical = Vector3.Dot(delta, up);
        var side = delta - up * vertical;
        if (vertical > 0f)
            Slide(ref backend, ref position, up * vertical, MotorPhase.Up, s, wasGrounded, ref result);
        if (side.LengthSquared() > s.MinMove * s.MinMove)
            Slide(ref backend, ref position, side, MotorPhase.Side, s, wasGrounded, ref result);
        if (vertical < 0f)
            Slide(ref backend, ref position, up * vertical, MotorPhase.Down, s, wasGrounded, ref result);

        Probe(ref backend, position, s, ref result);
        // Walking off a small drop (or down a slope faster than gravity pulls): stick to the ground below, unless moving up.
        if (!result.Grounded && wasGrounded && vertical <= 0f && s.SnapDistance > 0f
            && backend.Sweep(position, -up, s.SnapDistance + s.Skin, out var snap) && Ground(ref backend, snap, s, out _))
        {
            var drop = MathF.Max(snap.Distance - s.Skin / MathF.Max(Vector3.Dot(snap.Normal, up), 1e-3f), 0f);
            position -= up * drop;
            if (backend.OverlapSeen) Depenetrate(ref backend, ref position, s);
            Probe(ref backend, position, s, ref result);
        }
        if (result.Grounded) result.Below = true;
        return result;
    }

    private static bool Walkable(Vector3 normal, in MotorSettings s) => Vector3.Dot(normal, s.Up) >= s.CosSlopeLimit - 1e-4f;

    /// <summary>
    /// Whether a hit is ground to stand on, and its surface normal. A rounded shape resting on a ledge touches the
    /// edge with a tilted normal; a short ray just inside the edge finds the face it belongs to, and a walkable face
    /// makes the edge walkable too.
    /// </summary>
    private static bool Ground<TBackend>(ref TBackend backend, in MotorHit hit, in MotorSettings s, out Vector3 surface)
        where TBackend : struct, IMotorBackend
    {
        surface = hit.Normal;
        if (Walkable(hit.Normal, s)) return true;
        var up = s.Up;
        var nUp = Vector3.Dot(hit.Normal, up);
        if (nUp <= 1e-3f) return false;
        var inward = hit.Normal - up * nUp; // points away from the obstacle, sideways
        var inwardLength = inward.Length();
        if (inwardLength > 1e-6f) inward /= inwardLength;
        var probe = s.Skin * 2f;
        if (!backend.Raycast(hit.Point - inward * probe + up * probe, -up, probe * 2f, out var face) || !Walkable(face, s))
            return false;
        surface = face;
        return true;
    }

    /// <summary>Whether a hit is within <see cref="MotorSettings.StepHeight"/> of the shape's bottom at <paramref name="position"/>.</summary>
    private static bool Low(in MotorHit hit, Vector3 position, in MotorSettings s) =>
        Vector3.Dot(hit.Point - position, s.Up) - s.Bottom <= s.StepHeight + s.Skin;

    /// <summary>Finds the ground just below: a walkable surface within twice the skin width.</summary>
    private static void Probe<TBackend>(ref TBackend backend, Vector3 position, in MotorSettings s, ref MotorResult result)
        where TBackend : struct, IMotorBackend
    {
        result.Grounded = false;
        result.GroundNormal = Vector3.Zero;
        result.GroundPoint = Vector3.Zero;
        result.GroundEntity = default;
        if (!backend.Sweep(position, -s.Up, s.Skin * 2f, out var hit) || !Ground(ref backend, hit, s, out var surface))
            return;
        result.Grounded = true;
        result.GroundNormal = surface;
        result.GroundPoint = hit.Point;
        result.GroundEntity = hit.Entity;
    }

    /// <summary>Pushes the shape out of everything it overlaps, plus the skin width, in a few passes.</summary>
    private void Depenetrate<TBackend>(ref TBackend backend, ref Vector3 position, in MotorSettings s)
        where TBackend : struct, IMotorBackend
    {
        backend.OverlapSeen = false;
        for (var pass = 0; pass < DepenetrationPasses; pass++)
        {
            var count = backend.Penetrations(position, _contacts);
            if (count == 0) return;
            // Gauss-Seidel over the contacts: the smallest push that clears every one of them (opposing contacts, a
            // gap narrower than the shape, settle on a compromise and the next pass refines it).
            var push = Vector3.Zero;
            for (var it = 0; it < 4; it++)
            {
                for (var i = 0; i < count; i++)
                {
                    ref readonly var c = ref _contacts[i];
                    var deficit = c.Depth + s.Skin - Vector3.Dot(push, c.Normal);
                    if (deficit > 0f) push += c.Normal * deficit;
                }
            }
            if (push.LengthSquared() <= s.MinMove * s.MinMove) return;
            position += push;
        }
    }

    private void Slide<TBackend>(ref TBackend backend, ref Vector3 position, Vector3 delta, MotorPhase phase, in MotorSettings s,
        bool wasGrounded, ref MotorResult result)
        where TBackend : struct, IMotorBackend
    {
        var up = s.Up;
        var remaining = delta;
        var planes = 0;
        var stepped = false;
        for (var iteration = 0; iteration < s.MaxIterations; iteration++)
        {
            var length = remaining.Length();
            if (length <= s.MinMove) break;
            var dir = remaining / length;
            if (!backend.Sweep(position, dir, length + s.Skin, out var hit))
            {
                position += remaining;
                break;
            }

            var n = hit.Normal;
            var approach = MathF.Max(-Vector3.Dot(dir, n), 1e-4f);
            // Stop where the gap along the normal is the skin width.
            var travel = Math.Clamp(hit.Distance - s.Skin / approach, 0f, length);
            position += dir * travel;
            remaining = dir * (length - travel);

            var nUp = Vector3.Dot(n, up);
            var walkable = nUp >= s.CosSlopeLimit - 1e-4f;
            // A ledge's edge: walkable when landing on it, and climbable (rounded shapes roll over it) when it is no
            // higher than a step.
            if (!walkable && nUp > 1e-3f && phase != MotorPhase.Up
                && (phase == MotorPhase.Down || Low(hit, position, s)) && Ground(ref backend, hit, s, out _))
                walkable = true;
            var ceiling = nUp <= -s.CosSlopeLimit + 1e-4f;
            if (walkable) result.Below = true;
            else if (ceiling) result.Above = true;
            else result.Sides = true;
            if (phase == MotorPhase.Carry)
            {
                // Carried into something: no hit event (the platform did it), just slide along it, or stop at a ceiling.
                if (ceiling) break;
                remaining = Clip(remaining, n);
                AddPlane(n, ref planes);
                if (Vector3.Dot(remaining, delta) <= 0f) break;
                continue;
            }
            Record(hit, dir, length, (length - travel) * approach, walkable);

            if (phase == MotorPhase.Down && walkable)
                break; // landed: walkable ground stops the fall instead of sliding down it

            var clip = n;
            if (phase == MotorPhase.Side)
            {
                if (walkable)
                {
                    // Walking up a slope: follow its surface at the intended speed.
                    var along = remaining - n * Vector3.Dot(remaining, n);
                    var alongLength = along.Length();
                    if (alongLength > s.MinMove)
                    {
                        remaining = along * (remaining.Length() / alongLength);
                        AddPlane(n, ref planes);
                        continue;
                    }
                }
                else
                {
                    if (!stepped && s.CanStep && wasGrounded && s.StepHeight > 0f && !ceiling
                        && TryStep(ref backend, ref position, ref remaining, s))
                    {
                        stepped = true;
                        planes = 0;
                        continue;
                    }
                    // A wall or a too-steep slope: slide along it horizontally, never up it.
                    clip = n - up * nUp;
                    var clipLength = clip.Length();
                    if (clipLength <= 1e-4f) break;
                    clip /= clipLength;
                }
            }

            remaining = Clip(remaining, clip);
            // Creases: a slide that goes back into an earlier plane follows the line where the two meet; three or
            // more planes (a corner) stop it. In 2D the line is out of the plane, so two walls simply stop it.
            for (var p = 0; p < planes; p++)
            {
                if (Vector3.Dot(remaining, _planes[p]) >= -1e-6f) continue;
                var crease = Vector3.Cross(_planes[p], clip);
                var creaseLength = crease.Length();
                if (creaseLength <= 1e-4f)
                {
                    remaining = Vector3.Zero;
                    break;
                }
                crease /= creaseLength;
                remaining = crease * Vector3.Dot(remaining, crease);
                for (var q = 0; q < planes; q++)
                {
                    if (q != p && Vector3.Dot(remaining, _planes[q]) < -1e-6f)
                    {
                        remaining = Vector3.Zero;
                        break;
                    }
                }
                break;
            }
            AddPlane(clip, ref planes);
            // Never turn back against the intended motion (that's how corners make characters jitter).
            if (Vector3.Dot(remaining, delta) <= 0f) break;
        }
        if (backend.OverlapSeen) Depenetrate(ref backend, ref position, s);
    }

    /// <summary>
    /// Tries to climb a ledge no higher than the step height: up, forward, then down onto walkable ground. On success
    /// moves <paramref name="position"/> onto the step and shortens <paramref name="remaining"/> by the forward part.
    /// </summary>
    private static bool TryStep<TBackend>(ref TBackend backend, ref Vector3 position, ref Vector3 remaining, in MotorSettings s)
        where TBackend : struct, IMotorBackend
    {
        var up = s.Up;
        var length = remaining.Length();
        if (length <= s.MinMove) return false;
        var dir = remaining / length;

        var rise = s.StepHeight;
        if (backend.Sweep(position, up, s.StepHeight + s.Skin, out var top))
            rise = Math.Clamp(top.Distance - s.Skin / MathF.Max(-Vector3.Dot(up, top.Normal), 1e-3f), 0f, s.StepHeight);
        if (rise <= s.Skin) return false;
        var raised = position + up * rise;

        var forward = length;
        if (backend.Sweep(raised, dir, length + s.Skin, out var wall))
            forward = Math.Clamp(wall.Distance - s.Skin / MathF.Max(-Vector3.Dot(dir, wall.Normal), 1e-4f), 0f, length);
        // Must clear the ledge by more than the skin, or it's the same wall again.
        if (forward <= s.Skin) return false;
        var ahead = raised + dir * forward;

        // The landing must be walkable and no higher than a step above where the move started.
        if (!backend.Sweep(ahead, -up, rise + s.Skin, out var ground) || !Low(ground, position, s) || !Ground(ref backend, ground, s, out _))
            return false;
        var drop = Math.Clamp(ground.Distance - s.Skin / MathF.Max(Vector3.Dot(ground.Normal, up), 1e-3f), 0f, rise);
        position = ahead - up * drop;
        remaining = dir * (length - forward);
        return true;
    }

    private static Vector3 Clip(Vector3 v, Vector3 n)
    {
        var into = Vector3.Dot(v, n);
        return into < 0f ? v - n * into : v;
    }

    private void AddPlane(Vector3 n, ref int planes)
    {
        if (planes < MaxPlanes) _planes[planes++] = n;
    }

    private void Record(in MotorHit hit, Vector3 dir, float length, float blocked, bool below)
    {
        // One record per entity per move (the latest contact wins, the blocked amounts add up).
        for (var i = 0; i < RecordCount; i++)
        {
            ref var r = ref Records[i];
            if (r.Entity != hit.Entity) continue;
            r.Point = hit.Point;
            r.Normal = hit.Normal;
            r.Direction = dir;
            r.Length = length;
            r.Blocked += blocked;
            r.Below |= below;
            return;
        }
        if (RecordCount == MaxRecords) return;
        Records[RecordCount++] = new MotorRecord
        {
            Entity = hit.Entity, Point = hit.Point, Normal = hit.Normal, Direction = dir, Length = length, Blocked = blocked, Below = below,
        };
    }
}
