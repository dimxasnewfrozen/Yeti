using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Physics3D;

/// <summary>The collision shape of one ragdoll bone (see <see cref="RagdollBone"/>).</summary>
public enum RagdollShape
{
    /// <summary>A capsule from the bone's head to its tail (the default).</summary>
    Capsule,

    /// <summary>A box along the bone: <see cref="RagdollBone.Size"/>, or the radius squared by the length.</summary>
    Box,

    /// <summary>A sphere of <see cref="RagdollBone.Radius"/> around the middle of the bone (a head).</summary>
    Sphere,
}

/// <summary>How a ragdoll bone hangs from its parent's body.</summary>
public enum RagdollJoint
{
    /// <summary>A swing-twist joint: a cone of <see cref="RagdollBone.MaxSwing"/> and a twist range (hips, shoulders, neck).</summary>
    SwingTwist,

    /// <summary>A hinge about <see cref="RagdollBone.HingeAxis"/> with an angle range (knees, elbows).</summary>
    Hinge,
}

/// <summary>
/// One body of a <see cref="RagdollProfile"/>. Lengths are in world units (meters), angles in degrees. Zero or empty
/// fields take the profile's defaults.
/// </summary>
public struct RagdollBone
{
    /// <summary>The skeleton bone the body follows (exact name first, then ignoring case).</summary>
    public string? Bone;

    /// <summary>
    /// The bone whose body this one hangs from; empty: the nearest ancestor with a body. For rigs that hang feet or hands
    /// off the root (IK target bones), name the limb here.
    /// </summary>
    public string? Parent;

    /// <summary>The bone the body reaches to; empty: the middle of the bone's children (leaf bones continue their parent's direction).</summary>
    public string? Tail;

    /// <summary>The shape. Capsule by default.</summary>
    public RagdollShape Shape;

    /// <summary>The radius; 0: the length × <see cref="RagdollProfile.RadiusScale"/>.</summary>
    public float Radius;

    /// <summary>The length; 0: from the tail.</summary>
    public float Length;

    /// <summary>A box's full size (X, Y across the bone, Z along it); zero: from the radius and length.</summary>
    public Vector3 Size;

    /// <summary>The joint to the parent body.</summary>
    public RagdollJoint Joint;

    /// <summary>The largest swing of a swing-twist joint, degrees; 0: <see cref="RagdollProfile.MaxSwing"/>.</summary>
    [Range(0, 180), Unit(FieldUnit.Degrees)]
    public float MaxSwing;

    /// <summary>The twist range of a swing-twist joint or the angle range of a hinge, degrees; both 0: the profile's twist range.</summary>
    public float MinAngle, MaxAngle;

    /// <summary>A hinge's axis in the bone's own space (as the skeleton's bind pose orients it); zero: +X.</summary>
    public Vector3 HingeAxis;

    /// <summary>A body for <paramref name="bone"/> with the profile's defaults.</summary>
    public RagdollBone(string bone) => Bone = bone;
}

/// <summary>
/// How a skeleton becomes a ragdoll: which bones get bodies, their shapes and joints, and the defaults. A data asset
/// (<c>&lt;name&gt;.ragdoll.data.json</c>), or built in code. Without <see cref="Bones"/>, every bone at least
/// <see cref="MinBoneLength"/> long (to the middle of its children) gets a capsule and a swing-twist joint.
/// </summary>
[DataAsset, SceneName("yeti.ragdoll-profile")]
public sealed class RagdollProfile
{
    /// <summary>The conventional file suffix: <c>.ragdoll.data.json</c>.</summary>
    public const string Suffix = ".ragdoll.data.json";

    /// <summary>The bodies; null or empty: chosen automatically.</summary>
    public RagdollBone[]? Bones;

    /// <summary>Automatic bodies: the shortest bone that gets one (world units). 0.05 by default.</summary>
    [Range(0)]
    public float MinBoneLength = 0.05f;

    /// <summary>Automatic bodies: the most bodies. 24 by default.</summary>
    public int MaxBodies = 24;

    /// <summary>A body's radius as a fraction of its length when it has none. 0.2 by default.</summary>
    [Range(0)]
    public float RadiusScale = 0.2f;

    /// <summary>The smallest radius (world units). 0.02 by default.</summary>
    [Range(0)]
    public float MinRadius = 0.02f;

    /// <summary>The whole ragdoll's mass, shared by volume. 70 by default.</summary>
    [Range(0), Unit(FieldUnit.Kilograms)]
    public float TotalMass = 70f;

    /// <summary>Swing-twist joints' largest swing, degrees. 40 by default.</summary>
    [Range(0, 180), Unit(FieldUnit.Degrees)]
    public float MaxSwing = 40f;

    /// <summary>Swing-twist joints' twist range, degrees. -30..30 by default.</summary>
    public float MinTwist = -30f, MaxTwist = 30f;

    /// <summary>Linear and angular damping of every body, per second. 0.05 and 0.6 by default (limbs settle instead of spinning).</summary>
    public float LinearDamping = 0.05f, AngularDamping = 0.6f;

    /// <summary>Friction of every body. 0.8 by default.</summary>
    [Range(0)]
    public float Friction = 0.8f;

    /// <summary>The bodies' collision category and mask. 1 and all by default; leave your character controllers out of the mask.</summary>
    public uint Category = 1, Mask = uint.MaxValue;

    /// <summary>Whether the ragdoll's bodies collide with each other (joined bodies never do). False by default.</summary>
    public bool SelfCollision;

    /// <summary>Whether the character's transform follows the root body while active (for culling and attachments). True by default.</summary>
    public bool FollowRoot = true;
}

/// <summary>Marks a ragdoll body: whose it is and which bone it carries. Plain data, added by <see cref="Ragdolls"/>.</summary>
public struct RagdollBody : IComponent
{
    /// <summary>The character whose ragdoll this body belongs to.</summary>
    public Entity Character;

    /// <summary>The skeleton bone it carries.</summary>
    public int Bone;
}

/// <summary>An active ragdoll's state, from <see cref="Ragdolls.TryGetInfo"/>: what a get-up needs to match the pose.</summary>
public struct RagdollInfo
{
    /// <summary>The root body's world position (usually the hips).</summary>
    public Vector3 RootPosition;

    /// <summary>The root body's world rotation.</summary>
    public Quaternion RootRotation;

    /// <summary>The root body's velocity (m/s); near zero once the ragdoll has settled.</summary>
    public Vector3 RootVelocity;

    /// <summary>Whether the character's front faces up (on its back) rather than down.</summary>
    public bool FaceUp;

    /// <summary>The horizontal direction from the hips towards the head (unit, or zero when upright).</summary>
    public Vector3 HeadDirection;

    /// <summary>The number of bodies.</summary>
    public int BodyCount;
}

/// <summary>
/// Turns animated characters into ragdolls and back. A headless resource added by <see cref="Physics3DPlugin"/>: the
/// physics side runs on servers too (they can simulate ragdolls, or skip them).
/// </summary>
/// <remarks>
/// <para><b>Activate</b> builds dynamic bodies (one per chosen bone) at the bones' current world poses, joins them with
/// <see cref="Joint3D"/> swing-twist or hinge joints whose limits start centred on the current pose, gives them the
/// character's velocity, applies an impulse at a point to the nearest body, and hands the bones to the bodies through
/// <see cref="SkeletonPoses"/> (the client then draws the skinned model where the bodies are, blended in over
/// <c>blendIn</c> seconds). The skeleton and pose come from <see cref="SkeletonPoses.Source"/> (the client's animators),
/// or are passed in (servers).</para>
/// <para><b>Deactivate</b> removes the bodies and fades the model back to its animation from the last ragdoll pose.
/// Getting up is the game's: read <see cref="TryGetInfo"/> (face up or down, where the hips lie), place the character
/// there (the <c>position</c>/<c>rotation</c> arguments) and play a matching get-up clip while the pose blends.</para>
/// <para>Each body carries a <see cref="RagdollBody"/>; bodies of one ragdoll share a collision <see cref="Collider3D.Group"/>
/// unless <see cref="RagdollProfile.SelfCollision"/> is on. Turn off or mask out the character's own controller while
/// ragdolled, or the bodies and the controller push each other.</para>
/// </remarks>
public sealed class Ragdolls
{
    /// <summary>A character's ragdoll: its bodies and the bones they pose.</summary>
    private sealed class Active
    {
        public readonly List<Entity> Bodies = [];
        public readonly List<int> Bones = [];
        public Entity Root;
        public Vector3 Offset;
        public Vector3 FrontLocal, UpLocal;
        public bool Follow;
    }

    private readonly World _world;
    private readonly PhysicsWorld3D _physics;
    private readonly SkeletonPoses _poses;
    private readonly Dictionary<Entity, Active> _active = new();
    private readonly List<Entity> _gone = [];
    private int _group = 0x40000000;

    internal Ragdolls(World world, PhysicsWorld3D physics, SkeletonPoses poses)
    {
        _world = world;
        _physics = physics;
        _poses = poses;
    }

    internal ILogger? Log { get; set; }

    /// <summary>The profile used when none is given. Automatic bodies by default.</summary>
    public RagdollProfile DefaultProfile { get; set; } = new();

    /// <summary>The number of active ragdolls.</summary>
    public int Count => _active.Count;

    /// <summary>Whether <paramref name="character"/> is a ragdoll now.</summary>
    public bool IsActive(Entity character) => _active.ContainsKey(character);

    /// <summary>
    /// Makes <paramref name="character"/> a ragdoll, reading its skeleton and current pose from
    /// <see cref="SkeletonPoses.Source"/> (the client's animators). False when there is none or it has no posed skeleton.
    /// </summary>
    /// <param name="character">The animated character.</param>
    /// <param name="impulse">An impulse (N·s) for the body nearest <paramref name="point"/>; zero for none.</param>
    /// <param name="point">Where the impulse lands (world); null: the character's position.</param>
    /// <param name="profile">The bodies and joints; null: <see cref="DefaultProfile"/>.</param>
    /// <param name="blendIn">Seconds to blend from the animation to the bodies; 0 switches at once.</param>
    /// <param name="velocity">The bodies' starting velocity (the character's motion), m/s.</param>
    public bool Activate(Entity character, Vector3 impulse = default, Vector3? point = null, RagdollProfile? profile = null, float blendIn = 0f,
        Vector3 velocity = default)
    {
        if (_poses.Source is not { } source || !character.IsAlive || source.GetSkeleton(character) is not { } skeleton) return false;
        var world = new Matrix4x4[skeleton.BoneCount];
        return source.TryGetBoneWorldMatrices(character, world) && Activate(character, skeleton, world, impulse, point, profile, blendIn, velocity);
    }

    /// <summary>
    /// Makes <paramref name="character"/> a ragdoll from an explicit skeleton and pose (each bone's world matrix): for
    /// servers and tools without animation. See <see cref="Activate(Entity, Vector3, Vector3?, RagdollProfile?, float, Vector3)"/>.
    /// </summary>
    public bool Activate(Entity character, SkeletonDefinition skeleton, ReadOnlySpan<Matrix4x4> boneWorld, Vector3 impulse = default, Vector3? point = null,
        RagdollProfile? profile = null, float blendIn = 0f, Vector3 velocity = default)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (!character.IsAlive || boneWorld.Length < skeleton.BoneCount) return false;
        if (_active.Remove(character, out var previous)) RemoveBodies(previous);
        profile ??= DefaultProfile;
        var n = skeleton.BoneCount;
        var parents = skeleton.Parents;

        // The bones' world poses.
        var head = new Vector3[n];
        var rotation = new Quaternion[n];
        for (var b = 0; b < n; b++)
        {
            Matrix4x4.Decompose(boneWorld[b], out _, out var r, out var t);
            head[b] = t;
            rotation[b] = Quaternion.Normalize(r);
        }

        // Which bones get bodies, with their settings.
        var settings = new RagdollBone?[n];
        if (profile.Bones is { Length: > 0 } listed)
        {
            foreach (var entry in listed)
            {
                var b = skeleton.Find(entry.Bone);
                if (b < 0) Log?.LogWarning("Ragdoll profile names bone '{Bone}', which the skeleton doesn't have; skipped.", entry.Bone);
                else settings[b] ??= entry;
            }
        }
        else
        {
            var count = 0;
            for (var b = 0; b < n && count < profile.MaxBodies; b++)
            {
                if (!HasChildren(parents, b) || Vector3.Distance(head[b], ChildCenter(parents, head, b)) < profile.MinBoneLength) continue;
                settings[b] = new RagdollBone(skeleton.Names[b]);
                count++;
            }
        }

        // Each body's parent body: named, or the nearest ancestor with one. Order parents first.
        var jointParent = new int[n];
        for (var b = 0; b < n; b++)
        {
            jointParent[b] = -1;
            if (settings[b] is not { } s) continue;
            var named = skeleton.Find(s.Parent);
            if (named >= 0 && settings[named] != null && named != b) jointParent[b] = named;
            else
                for (int p = parents[b], guard = 0; p >= 0 && guard <= n; p = parents[p], guard++)
                    if (settings[p] != null)
                    {
                        jointParent[b] = p;
                        break;
                    }
        }
        var order = new List<int>();
        var depth = new int[n];
        for (var b = 0; b < n; b++)
        {
            if (settings[b] == null) continue;
            var d = 0;
            for (var p = jointParent[b]; p >= 0 && d <= n; p = jointParent[p]) d++;
            depth[b] = d;
            order.Add(b);
        }
        if (order.Count == 0) return false;
        order.Sort((x, y) => depth[x] != depth[y] ? depth[x].CompareTo(depth[y]) : x.CompareTo(y));

        // Segments: head to tail, radius, volume.
        var tail = new Vector3[n];
        var radius = new float[n];
        var volume = new float[n];
        var totalVolume = 0f;
        foreach (var b in order)
        {
            var s = settings[b]!.Value;
            Vector3 direction;
            var named = skeleton.Find(s.Tail);
            if (named >= 0) direction = head[named] - head[b];
            else if (HasChildren(parents, b)) direction = ChildCenter(parents, head, b) - head[b];
            else
            {
                var p = jointParent[b] >= 0 ? jointParent[b] : parents[b];
                direction = p >= 0 ? (head[b] - head[p]) * 0.5f : Vector3.Transform(Vector3.UnitY, rotation[b]) * 0.1f;
            }
            var length = direction.Length();
            if (length < 1e-5f) direction = Vector3.Transform(Vector3.UnitY, rotation[b]) * 0.1f;
            if (s.Length > 0) direction = Vector3.Normalize(direction) * s.Length;
            tail[b] = head[b] + direction;
            length = direction.Length();
            radius[b] = Math.Max(s.Radius > 0 ? s.Radius : length * profile.RadiusScale, profile.MinRadius);
            var r = radius[b];
            volume[b] = s.Shape switch
            {
                RagdollShape.Sphere => 4f / 3f * MathF.PI * r * r * r,
                RagdollShape.Box => BoxSize(s, r, length) is var size ? size.X * size.Y * size.Z : 0f,
                _ => MathF.PI * r * r * Math.Max(length - 2 * r, 0f) + 4f / 3f * MathF.PI * r * r * r,
            };
            totalVolume += volume[b];
        }
        var density = totalVolume > 0 && profile.TotalMass > 0 ? profile.TotalMass / totalVolume : 1f;

        // Bodies, then joints whose limits start centred on the current pose.
        var active = new Active { Follow = profile.FollowRoot };
        var group = profile.SelfCollision ? 0 : ++_group;
        var bodyRotation = new Quaternion[n];
        var bodyOf = new Entity[n];
        var drives = new BoneDrive[order.Count];
        var swingTo = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2); // a capsule's local Y onto the body's Z
        for (var i = 0; i < order.Count; i++)
        {
            var b = order[i];
            var s = settings[b]!.Value;
            var w = tail[b] - head[b];
            var length = w.Length();
            var dir = length > 1e-6f ? w / length : Vector3.UnitY;
            var parent = jointParent[b];
            // The body's Z runs along the bone; a child's frame is its parent's turned by the shortest arc onto the bone,
            // so the twist frames line up at the start and the limits are centred on this pose.
            var r = parent >= 0
                ? Quaternion.Normalize(bodyRotation[parent] * PhysicsWorld3D.FromTo(Vector3.UnitZ, Vector3.Transform(dir, Quaternion.Conjugate(bodyRotation[parent]))))
                : PhysicsWorld3D.FromTo(Vector3.UnitZ, dir);
            bodyRotation[b] = r;
            var collider = s.Shape switch
            {
                RagdollShape.Sphere => Collider3D.Sphere(radius[b], new Vector3(0, 0, length * 0.5f)),
                RagdollShape.Box => Collider3D.Box(BoxSize(s, radius[b], length), new Vector3(0, 0, length * 0.5f)),
                _ => Collider3D.Capsule(radius[b], Math.Max(length, 2 * radius[b]), new Vector3(0, 0, length * 0.5f)) with { Rotation = swingTo },
            };
            collider.Density = density;
            collider.Friction = profile.Friction;
            collider.Category = profile.Category;
            collider.Mask = profile.Mask;
            collider.Group = group;
            var body = _world.CreateEntity(new Transform3D(head[b], r),
                new RigidBody3D(BodyType3D.Dynamic) { LinearDamping = profile.LinearDamping, AngularDamping = profile.AngularDamping },
                collider, new RagdollBody { Character = character, Bone = b });
            body.EnableInterpolation();
            bodyOf[b] = body;
            if (parent >= 0) body.Add(JointFor(s, profile, bodyRotation[parent], r, head[parent], head[b], dir, rotation[b], bodyOf[parent]));
            else active.Root = body;
            active.Bodies.Add(body);
            active.Bones.Add(b);
            var bodyMatrix = Matrix4x4.CreateFromQuaternion(r);
            bodyMatrix.Translation = head[b];
            Matrix4x4.Invert(bodyMatrix, out var inverse);
            drives[i] = new BoneDrive { Bone = b, Body = body, Offset = boneWorld[b] * inverse };
        }

        // The character's front and up in the root body's frame, for TryGetInfo.
        // In world space: the character may be a child (prefab content under its link root).
        var characterRotation = character.Has<Transform3D>() && Matrix4x4.Decompose(character.ComputeWorldMatrix(), out _, out var cr, out _)
            ? Quaternion.Normalize(cr) : Quaternion.Identity;
        var rootRotation = bodyRotation[order[0]];
        active.FrontLocal = Vector3.Transform(Vector3.Transform(Vector3.UnitZ, characterRotation), Quaternion.Conjugate(rootRotation));
        active.UpLocal = Vector3.Transform(Vector3.Transform(Vector3.UnitY, characterRotation), Quaternion.Conjugate(rootRotation));
        active.Offset = (character.Has<Transform3D>() ? character.ComputeWorldMatrix().Translation : head[order[0]]) - head[order[0]];
        _active[character] = active;

        if (velocity != Vector3.Zero && float.IsFinite(velocity.X + velocity.Y + velocity.Z))
            foreach (var body in active.Bodies) _physics.SetVelocity(body, velocity);
        if (impulse != Vector3.Zero)
        {
            var at = point ?? head[order[0]];
            var nearest = order[0];
            var best = float.MaxValue;
            foreach (var b in order)
            {
                var d = DistanceToSegment(at, head[b], tail[b]) - radius[b];
                if (d < best) (best, nearest) = (d, b);
            }
            _physics.ApplyImpulse(bodyOf[nearest], impulse, at);
        }
        _poses.Drive(character, drives, blendIn);
        return true;
    }

    /// <summary>
    /// Ends <paramref name="character"/>'s ragdoll: removes its bodies and fades the model back to its animation over
    /// <paramref name="blendOut"/> seconds from the last ragdoll pose. Optionally moves the character first (to where the
    /// get-up starts; see <see cref="TryGetInfo"/>), teleporting it so it doesn't smear. False if it wasn't a ragdoll.
    /// </summary>
    public bool Deactivate(Entity character, float blendOut = 0.3f, Vector3? position = null, Quaternion? rotation = null)
    {
        if (!_active.Remove(character, out var active)) return false;
        if (character.IsAlive && (position != null || rotation != null) && character.TryGet<Transform3D>(out var t))
            character.Teleport(new Transform3D(position ?? t.Position, rotation ?? t.Rotation, t.Scale));
        RemoveBodies(active);
        _poses.Release(character, blendOut);
        return true;
    }

    /// <summary>Where an active ragdoll lies (for a get-up). False if <paramref name="character"/> isn't a ragdoll.</summary>
    public bool TryGetInfo(Entity character, out RagdollInfo info)
    {
        info = default;
        if (!_active.TryGetValue(character, out var active) || !active.Root.IsAlive) return false;
        var t = active.Root.Get<Transform3D>();
        info.RootPosition = t.Position;
        info.RootRotation = t.Rotation;
        info.RootVelocity = _physics.HasBody(active.Root) ? _physics.GetVelocity(active.Root) : Vector3.Zero;
        info.FaceUp = Vector3.Transform(active.FrontLocal, t.Rotation).Y > 0f;
        var up = Vector3.Transform(active.UpLocal, t.Rotation);
        var flat = new Vector3(up.X, 0f, up.Z);
        info.HeadDirection = flat.LengthSquared() > 1e-6f ? Vector3.Normalize(flat) : Vector3.Zero;
        info.BodyCount = active.Bodies.Count;
        return true;
    }

    /// <summary>
    /// Writes <paramref name="character"/>'s ragdoll bodies into <paramref name="bodies"/> (root first); returns how many
    /// there are (0 if it isn't a ragdoll). Read a body's bone from its <see cref="RagdollBody"/>.
    /// </summary>
    public int GetBodies(Entity character, Span<Entity> bodies)
    {
        if (!_active.TryGetValue(character, out var active)) return 0;
        for (var i = 0; i < active.Bodies.Count && i < bodies.Length; i++) bodies[i] = active.Bodies[i];
        return active.Bodies.Count;
    }

    /// <summary>Per fixed step, after physics: characters follow their root bodies; deleted characters lose their bodies.</summary>
    internal void Step()
    {
        if (_active.Count == 0) return;
        _gone.Clear();
        foreach (var (character, active) in _active)
        {
            if (!character.IsAlive)
            {
                _gone.Add(character);
                continue;
            }
            if (!active.Follow || !active.Root.IsAlive || !character.Has<Transform3D>()) continue;
            var follow = active.Root.Get<Transform3D>().Position + active.Offset; // world
            if (character.Parent.IsAlive) // a child: through its parent chain
            {
                if (!Matrix4x4.Invert(character.ParentWorldMatrix(), out var toLocal)) continue;
                follow = Vector3.Transform(follow, toLocal);
            }
            character.Get<Transform3D>().Position = follow;
        }
        foreach (var character in _gone)
        {
            RemoveBodies(_active[character]);
            _active.Remove(character);
            _poses.Remove(character);
        }
    }

    private static void RemoveBodies(Active active)
    {
        foreach (var body in active.Bodies)
            if (body.IsAlive) body.Delete();
        active.Bodies.Clear();
    }

    private static Joint3D JointFor(in RagdollBone s, RagdollProfile profile, Quaternion parentRotation, Quaternion rotation, Vector3 parentHead,
        Vector3 head, Vector3 direction, Quaternion boneRotation, Entity parentBody)
    {
        var anchorB = Vector3.Transform(head - parentHead, Quaternion.Conjugate(parentRotation));
        const float toRadians = MathF.PI / 180f;
        if (s.Joint == RagdollJoint.Hinge)
        {
            var axis = s.HingeAxis.LengthSquared() > 1e-12f ? Vector3.Normalize(s.HingeAxis) : Vector3.UnitX;
            var world = Vector3.Transform(axis, boneRotation);
            var axisA = Vector3.Transform(world, Quaternion.Conjugate(rotation));
            var axisB = Vector3.Transform(world, Quaternion.Conjugate(parentRotation));
            var start = TwistAngle(rotation, axisA, parentRotation, axisB);
            var (lo, hi) = s.MinAngle == 0 && s.MaxAngle == 0 ? (0f, 120f) : (s.MinAngle, s.MaxAngle);
            var hinge = Joint3D.Hinge(parentBody, Vector3.Zero, anchorB, axisA, axisB);
            hinge.EnableLimit = true;
            hinge.Lower = Wrap(start + lo * toRadians);
            hinge.Upper = Wrap(start + hi * toRadians);
            if (hinge.Lower > hinge.Upper) (hinge.Lower, hinge.Upper) = (-MathF.PI, MathF.PI);
            return hinge;
        }
        var twistAxisB = Vector3.Transform(direction, Quaternion.Conjugate(parentRotation));
        var twist = TwistAngle(rotation, Vector3.UnitZ, parentRotation, twistAxisB);
        var (min, max) = s.MinAngle == 0 && s.MaxAngle == 0 ? (profile.MinTwist, profile.MaxTwist) : (s.MinAngle, s.MaxAngle);
        var swing = (s.MaxSwing > 0 ? s.MaxSwing : profile.MaxSwing) * toRadians;
        return Joint3D.SwingTwist(parentBody, Vector3.Zero, anchorB, Vector3.UnitZ, twistAxisB, swing, Wrap(twist + min * toRadians), Wrap(twist + max * toRadians));
    }

    /// <summary>The hinge or twist angle physics will measure between the two bodies now (the joints' frames).</summary>
    internal static float TwistAngle(Quaternion movingRotation, Vector3 movingAxis, Quaternion baseRotation, Vector3 baseAxis)
    {
        var baseFrame = baseRotation * PhysicsWorld3D.FromTo(Vector3.UnitZ, Vector3.Normalize(baseAxis));
        var movingFrame = movingRotation * PhysicsWorld3D.FromTo(Vector3.UnitZ, Vector3.Normalize(movingAxis));
        var zero = Vector3.Transform(Vector3.UnitX, baseFrame);
        var axis = Vector3.Transform(Vector3.UnitZ, baseFrame);
        var x = Vector3.Transform(Vector3.UnitX, movingFrame);
        return MathF.Atan2(Vector3.Dot(Vector3.Cross(zero, x), axis), Vector3.Dot(zero, x));
    }

    private static float Wrap(float a) => Math.Clamp(a, -MathF.PI, MathF.PI);

    private static Vector3 BoxSize(in RagdollBone s, float radius, float length) =>
        s.Size.X > 0 && s.Size.Y > 0 && s.Size.Z > 0 ? s.Size : new Vector3(radius * 2, radius * 2, Math.Max(length, radius * 2));

    private static bool HasChildren(ReadOnlySpan<int> parents, int bone)
    {
        for (var i = 0; i < parents.Length; i++)
            if (parents[i] == bone && i != bone) return true;
        return false;
    }

    private static Vector3 ChildCenter(ReadOnlySpan<int> parents, Vector3[] head, int bone)
    {
        var sum = Vector3.Zero;
        var count = 0;
        for (var i = 0; i < parents.Length; i++)
            if (parents[i] == bone && i != bone)
            {
                sum += head[i];
                count++;
            }
        return count > 0 ? sum / count : head[bone];
    }

    private static float DistanceToSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        var t = ab.LengthSquared() > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f) : 0f;
        return Vector3.Distance(p, a + ab * t);
    }
}

/// <summary>Runs <see cref="Ragdolls"/>' per-step bookkeeping after the physics step.</summary>
internal sealed class RagdollSystem(Ragdolls ragdolls) : GameSystem
{
    protected override void OnUpdate() => ragdolls.Step();
}

/// <summary>
/// Moves character controllers whose <see cref="RootMotion"/> is in <see cref="RootMotionMode.Controller"/> mode: once
/// per fixed step, by the accumulated root motion plus <see cref="RootMotion.ControllerVelocity"/> × the step, through
/// <see cref="PhysicsWorld3D.Move"/>, and turns the transform by the accumulated yaw.
/// </summary>
internal sealed class RootMotionControllerSystem(PhysicsWorld3D physics) : QuerySystem<RootMotion, CharacterController3D, Transform3D>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var motion = ref chunk.Span1[i];
                if (motion.Mode != RootMotionMode.Controller) continue;
                motion.Consume(out var position, out var yaw);
                var transform = chunk.Span3[i];
                var move = RootMotion.ToWorld(transform, position, yaw, out var rotation) + motion.ControllerVelocity * Delta;
                var entity = chunk.Entities[i];
                chunk.Span3[i].Rotation = rotation;
                physics.Move(entity, move);
            }
    }
}
