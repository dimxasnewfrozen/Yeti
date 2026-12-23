using System.Numerics;
using Yeti.Animation;
using Yeti.Combat;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>
/// What a character wants to do this step: written by the player's controls (<see cref="PlayerControl"/>), by an enemy's
/// behaviour, by a script or from the network, and carried out by the movers and attacks. Added by them where it's missing.
/// </summary>
/// <remarks>
/// Set the buttons to true once per press; what carries one out sets it back to false, so a press from any phase counts
/// exactly once. <see cref="Move"/> stays until it is written again.
/// </remarks>
[Transient]
public struct CharacterInput : IComponent
{
    /// <summary>
    /// Where to go, 0 to 1 long (1 is full speed). In 3D, X is world +X and Y is world +Z; in 2D, X is right and Y is down.
    /// </summary>
    public Vector2 Move;

    /// <summary>Whether the run button is held.</summary>
    public bool Run;

    /// <summary>Jump was pressed.</summary>
    public bool Jump;

    /// <summary>The attack button was pressed.</summary>
    public bool Attack;

    /// <summary>The second attack button was pressed.</summary>
    public bool Attack2;

    /// <summary>Use what is in reach (a door, a pickup, an NPC) was pressed.</summary>
    public bool Interact;

    /// <summary>The world direction to aim attacks in. Zero (the default): where the character faces.</summary>
    public Vector3 Aim;

    /// <summary>Which way the character's camera looks, in degrees around +Y (0 looks towards −Z). Written by the follow camera.</summary>
    public float ViewYaw;

    /// <summary>A push to add to the character's speed (knockback, a jump pad), in units per second. The mover takes it and sets it back to zero.</summary>
    public Vector3 Push;
}

/// <summary>How fast a character really moves now, whatever it is moved by. Written by the movers, for HUDs, sounds and enemies' ears.</summary>
[Transient]
public struct CharacterSpeed : IComponent
{
    /// <summary>Its speed over the ground, in units per second, without a platform's.</summary>
    public float Value;

    /// <summary>Whether it stands on the ground (always, seen from above).</summary>
    public bool OnGround;

    /// <summary>Whether it only walks left and right: a platformer's character in 2D.</summary>
    public bool Sideways;
}

/// <summary>
/// The side a character is on. Members of a team don't hurt each other, and enemies look for members of other teams. It is
/// passed on to the character's hitboxes and hurtboxes, its own and its children's.
/// </summary>
[SceneName("yeti.gameplay.team")]
public struct Team : IComponent
{
    /// <summary>The team's number, your choice: 1 for the players and 2 for enemies, say. 0 is no team, which everyone can hurt.</summary>
    [Range(0)]
    public int Id;

    /// <summary>Team 1.</summary>
    public Team() => Id = 1;

    /// <summary>Team <paramref name="id"/>.</summary>
    public Team(int id) => Id = id;

    /// <summary>The team of <paramref name="entity"/>, or 0.</summary>
    public static int Of(Entity entity) => entity.IsAlive && entity.TryGet<Team>(out var team) ? team.Id : 0;

    /// <summary>Whether two characters are on the same team (0 is nobody's ally).</summary>
    public static bool AreAllies(Entity a, Entity b) => Of(a) is var team && team != 0 && team == Of(b);
}

/// <summary>Copies each <see cref="Team"/> to its character's hitboxes and hurtboxes.</summary>
internal sealed class TeamSystem : QuerySystem<Team>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++) Apply(chunk.Entities[i], chunk.Entities[i], chunk.Span1[i].Id);
    }

    private static void Apply(Entity entity, Entity owner, int team)
    {
        if (entity.Has<Hitbox>())
        {
            ref var hitbox = ref entity.Get<Hitbox>();
            hitbox.Team = team;
            if (entity != owner && hitbox.Owner == default) hitbox.Owner = owner;
        }
        if (entity.Has<Hurtbox>())
        {
            ref var hurtbox = ref entity.Get<Hurtbox>();
            hurtbox.Team = team;
            if (entity != owner && hurtbox.Owner == default) hurtbox.Owner = owner;
        }
        foreach (var child in entity.Children)
            if (!child.Has<Team>()) Apply(child, owner, team);
    }
}

/// <summary>
/// The animation graph parameters the behaviours set, on the character itself or on the first of its children that has
/// <see cref="AnimationParameters"/> (a model under it). Name your graph's parameters like these and it just works.
/// </summary>
public static class CharacterAnimation
{
    /// <summary>Float: how fast the character moves over the ground, in units per second.</summary>
    public const string Speed = "speed";

    /// <summary>Bool: whether it stands on the ground.</summary>
    public const string Grounded = "grounded";

    /// <summary>Trigger: it jumped.</summary>
    public const string Jump = "jump";

    /// <summary>Trigger: it attacks. An attack can name another.</summary>
    public const string Attack = "attack";

    /// <summary>Trigger: it was hurt and lives.</summary>
    public const string Hurt = "hurt";

    /// <summary>Bool: it is dead.</summary>
    public const string Dead = "dead";

    /// <summary>The entity whose <see cref="AnimationParameters"/> animate <paramref name="character"/>: itself or a descendant; a null entity when none has them.</summary>
    public static Entity Find(Entity character)
    {
        if (!character.IsAlive) return default;
        if (character.Has<AnimationParameters>()) return character;
        foreach (var child in character.Children)
            if (Find(child) is { IsAlive: true } found) return found;
        return default;
    }

    internal static void SetTrigger(Entity character, string? name)
    {
        if (!string.IsNullOrEmpty(name) && Find(character) is { IsAlive: true } target) target.Get<AnimationParameters>().SetTrigger(name);
    }

    internal static void SetBool(Entity character, string name, bool value)
    {
        if (Find(character) is { IsAlive: true } target) target.Get<AnimationParameters>().SetBool(name, value);
    }
}

/// <summary>Turning characters and finding their place in the world, whatever they are parented to.</summary>
public static class Facing
{
    /// <summary>The direction <paramref name="entity"/> faces in the world: its +Z in 3D, its +X in 2D. Unit length.</summary>
    public static Vector3 Of(Entity entity)
    {
        var forward = Vector3.TransformNormal(entity.Has<Transform2D>() ? Vector3.UnitX : Vector3.UnitZ, entity.ComputeWorldMatrix());
        var length = forward.Length();
        return length > 1e-6f ? forward / length : Vector3.UnitZ;
    }

    /// <summary>Turns a 3D entity about +Y to face the horizontal part of <paramref name="direction"/> (world space), at once.</summary>
    public static void Turn(Entity entity, Vector3 direction) => Turn(entity, direction, float.PositiveInfinity);

    /// <summary>Turns a 3D entity about +Y towards the horizontal part of <paramref name="direction"/> by at most <paramref name="degrees"/>.</summary>
    public static void Turn(Entity entity, Vector3 direction, float degrees)
    {
        if (!entity.Has<Transform3D>() || direction.X * direction.X + direction.Z * direction.Z < 1e-8f) return;
        var want = MathF.Atan2(direction.X, direction.Z);
        var parent = entity.Parent.IsAlive ? RotationOf(entity.ParentWorldMatrix()) : Quaternion.Identity;
        ref var transform = ref entity.Get<Transform3D>();
        var forward = Vector3.Transform(Vector3.UnitZ, parent * transform.Rotation);
        var now = MathF.Atan2(forward.X, forward.Z);
        var turn = MathF.IEEERemainder(want - now, MathF.Tau);
        var most = degrees * (MathF.PI / 180f);
        if (MathF.Abs(turn) > most) turn = MathF.CopySign(most, turn);
        transform.Rotation = Quaternion.Normalize(Quaternion.Conjugate(parent) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, now + turn));
    }

    internal static Quaternion RotationOf(in Matrix4x4 matrix) => Matrix4x4.Decompose(matrix, out _, out var rotation, out _) ? rotation : Quaternion.Identity;
}

/// <summary>Where an object of a scene begins, when it is inside a linked prefab.</summary>
internal static class Placed
{
    /// <summary>What to delete or count when <paramref name="entity"/> goes: the whole prefab instance it is part of, else itself.</summary>
    public static Entity RootOf(Entity entity)
    {
        var root = entity;
        while (root.HasTag<SceneLinkContent>() && root.Parent.IsAlive)
        {
            root = root.Parent;
            if (root.Has<SceneLink>() && !root.HasTag<SceneLinkContent>()) break;
        }
        return root;
    }

    /// <summary>Whether <paramref name="entity"/> is <paramref name="ancestor"/> or under it.</summary>
    public static bool IsWithin(Entity entity, Entity ancestor)
    {
        for (var e = entity; e.IsAlive; e = e.Parent)
            if (e == ancestor) return true;
        return false;
    }
}

/// <summary>
/// Where characters' bodies are, by their <see cref="Hurtbox"/>es: what pickups, doors, contact damage and projectiles
/// touch. A resource added by <see cref="GameplayPlugin"/>, for behaviours of your own.
/// </summary>
/// <remarks>Characters with a mover get a hurtbox of their controller's size when they have none.</remarks>
public sealed class CharacterBodies
{
    private struct Body
    {
        public Entity Owner;
        public WorldShape Shape;
    }

    private readonly Query<Hurtbox> _query;
    private Body[] _bodies = new Body[32];
    private int _count;

    internal CharacterBodies(World world) => _query = world.Query<Hurtbox>();

    /// <summary>Reads where every body is now. The behaviours' systems call it; call it too if yours runs after characters moved.</summary>
    public void Refresh()
    {
        _count = 0;
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var hurtbox = ref chunk.Span1[i];
                if (!hurtbox.Enabled) continue;
                var entity = chunk.Entities[i];
                if (_count == _bodies.Length) Array.Resize(ref _bodies, _count * 2);
                _bodies[_count++] = new Body { Owner = hurtbox.Owner == default ? entity : hurtbox.Owner, Shape = hurtbox.Shape.ToWorld(entity.ComputeWorldMatrix()) };
            }
    }

    /// <summary>
    /// Adds every character whose body overlaps <paramref name="shape"/> to <paramref name="results"/> (cleared first), each
    /// once, in a stable order.
    /// </summary>
    public void Overlap(in WorldShape shape, List<Entity> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        for (var i = 0; i < _count; i++)
            if (_bodies[i].Owner.IsAlive && CombatOverlap.Test(shape, _bodies[i].Shape, out _) && !results.Contains(_bodies[i].Owner)) results.Add(_bodies[i].Owner);
    }

    /// <summary>Whether <paramref name="character"/> or one of its children has a <see cref="Hurtbox"/>, so things can touch it.</summary>
    public static bool HasBody(Entity character)
    {
        if (character.Has<Hurtbox>()) return true;
        foreach (var child in character.Children)
            if (HasBody(child)) return true;
        return false;
    }

    /// <summary>The first body along a sphere's path that isn't <paramref name="ignore"/>'s or their team's, and where they touch.</summary>
    internal Entity Sweep(in WorldShape path, Vector3 from, Entity ignore, out Vector3 point)
    {
        point = default;
        var best = float.PositiveInfinity;
        Entity found = default;
        for (var i = 0; i < _count; i++)
        {
            ref readonly var body = ref _bodies[i];
            if (!body.Owner.IsAlive || body.Owner == ignore || Team.AreAllies(ignore, body.Owner) || !CombatOverlap.Test(path, body.Shape, out var at)) continue;
            var distance = Vector3.DistanceSquared(from, body.Shape.Center);
            if (distance >= best) continue;
            (best, found, point) = (distance, body.Owner, at);
        }
        return found;
    }
}

/// <summary>Whether something solid is between two points, and where: true with the point it is hit at.</summary>
/// <param name="from">The start, in world space.</param>
/// <param name="to">The end.</param>
/// <param name="ignore">Who is asking; not counted, and neither are other characters.</param>
/// <param name="point">Where the way is blocked.</param>
public delegate bool SolidTest(Vector3 from, Vector3 to, Entity ignore, out Vector3 point);

/// <summary>Sweeps a sphere through the level for the camera: true with how far its middle gets before it touches something that isn't a character.</summary>
public delegate bool SphereSweep(Vector3 from, Vector3 direction, float distance, float radius, uint mask, out float free);

/// <summary>
/// How the behaviours ask about the level's walls: projectiles stop at them and enemies can't see through them. A resource.
/// The physics parts of the package fill it in; without them nothing blocks. Replace a test with your own.
/// </summary>
public sealed class GameplaySpace
{
    /// <summary>The test for 3D objects; null: nothing is in the way.</summary>
    public SolidTest? Solid3D { get; set; }

    /// <summary>What keeps the follow camera out of walls in 3D; null: nothing does.</summary>
    public SphereSweep? Sweep3D { get; set; }

    /// <summary>What the follow camera looks through instead of staying in front of, besides characters; null: nothing. With the client package, whatever fades out of its way.</summary>
    public Func<Entity, bool>? CameraSeesThrough { get; set; }

    /// <summary>What the ground under a 3D point is made of, for <c>Footsteps</c>; null: nobody knows.</summary>
    public Func<Vector3, Surfaces.SurfaceMaterial>? Surface3D { get; set; }

    /// <summary>The test for 2D objects; null: nothing is in the way.</summary>
    public SolidTest? Solid2D { get; set; }

    /// <summary>Whether the way from one point to another is blocked, for something in 2D or 3D.</summary>
    public bool IsBlocked(bool is2D, Vector3 from, Vector3 to, Entity ignore, out Vector3 point)
    {
        point = default;
        return (is2D ? Solid2D : Solid3D) is { } test && test(from, to, ignore, out point);
    }
}

/// <summary>When a mover runs rather than walks.</summary>
public enum RunsWhen
{
    /// <summary>While the run button is held.</summary>
    Held,

    /// <summary>Always, except while the run button is held.</summary>
    NotHeld,

    /// <summary>Always.</summary>
    Always,
}

/// <summary>A character jumped.</summary>
/// <param name="Subject">Who.</param>
public readonly record struct Jumped(Entity Subject) : IGameplayEvent
{
    /// <inheritdoc />
    public Entity Other => default;
}

/// <summary>A character landed.</summary>
/// <param name="Subject">Who.</param>
/// <param name="Other">What on.</param>
/// <param name="Speed">How fast it fell, in units per second: for a dust cloud, or fall damage.</param>
public readonly record struct Landed(Entity Subject, Entity Other, float Speed) : IGameplayEvent;
