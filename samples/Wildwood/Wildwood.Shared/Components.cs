using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Scenes;

namespace Wildwood;

/// <summary>
/// The hunt's tuning, one data asset (<c>hunt.data.json</c>) the hunter prefab references: designers change speeds, the
/// bow and the hunt's pacing in the editor's Inspector (or the file), and a running game picks the change up (hot reload).
/// </summary>
[DataAsset]
[SceneName("wildwood.hunt-tuning")]
public sealed class HuntTuning
{
    /// <summary>Running and walking speed (m/s). Walking is quiet: the creature only hears running.</summary>
    public float RunSpeed = 4.2f, WalkSpeed = 1.7f;

    /// <summary>Speed while the bow is raised (m/s).</summary>
    public float AimMoveSpeed = 1.1f;

    /// <summary>How fast the hunter reaches its speed on the ground (m/s²) and turns to face its way (1/s).</summary>
    public float Acceleration = 24f, TurnRate = 10f;

    /// <summary>Gravity on the hunter (m/s²).</summary>
    public float Gravity = 20f;

    /// <summary>Seconds of drawing to reach a full draw.</summary>
    public float DrawSeconds = 0.9f;

    /// <summary>The least draw (0..1) that looses an arrow; letting go earlier lowers the bow without a shot.</summary>
    public float MinDraw = 0.35f;

    /// <summary>The arrow's speed at a full draw (m/s); a partial draw scales it down to half.</summary>
    public float ArrowSpeed = 52f;

    /// <summary>Gravity on arrows (m/s²): the drop the hunter has to aim over at long range.</summary>
    public float ArrowGravity = 9.81f;

    /// <summary>Damage of a full-draw hit (scaled by the draw like the speed).</summary>
    public float ArrowDamage = 120f;

    /// <summary>Seconds an arrow flies (or stays stuck) before it is removed.</summary>
    public float ArrowLife = 12f;

    /// <summary>Where an arrow leaves the bow, relative to the hunter's feet, facing its aim: up 1.45 m, 0.5 m ahead.</summary>
    public Vector3 ArrowOrigin = new(0.15f, 1.45f, 0.5f);

    /// <summary>The arrow prefab spawned on each shot (relative to the asset root).</summary>
    [AssetPath]
    public string ArrowPrefab = "arrow.prefab.json";

    /// <summary>Seconds the camera holds on the fallen creature before the fade to the end.</summary>
    public float EndHoldSeconds = 5f;

    /// <summary>Seconds of the fade to black.</summary>
    public float FadeSeconds = 2.5f;

    /// <summary>How close (m) the autopilot (smoke flow, tests) walks to the creature before it shoots.</summary>
    public float AutopilotShotRange = 16f;
}

/// <summary>The hunter: a character controller moved by <see cref="HunterSystem"/>, with a bow.</summary>
[SceneName("wildwood.hunter")]
public struct Hunter : IComponent
{
    /// <summary>The tuning it reads (speeds, the bow, the hunt's pacing).</summary>
    public DataAsset<HuntTuning> Tuning;

    /// <summary>The hunter's own velocity (m/s).</summary>
    public Vector3 Velocity;

    /// <summary>How far the bow is drawn, 0..1.</summary>
    public float Draw;

    /// <summary>Whether the bow is raised this step.</summary>
    public bool Aiming;

    /// <summary>The aim this step: world yaw about +Y (radians, 0 looks down +Z) and pitch (radians, up positive).</summary>
    public float AimYaw, AimPitch;

    /// <summary>Arrows loosed so far.</summary>
    public int Shots;
}

/// <summary>
/// One fixed step of the hunter's controls. The client fills it from the keys and the camera; the autopilot and tests
/// write it directly.
/// </summary>
[SceneName("wildwood.hunter-input")]
public struct HunterInput : IComponent
{
    /// <summary>The direction to move on the ground, world X and Z, length 0..1.</summary>
    public Vector2 Move;

    /// <summary>Walk (quietly) instead of run.</summary>
    public bool Walk;

    /// <summary>Hold to raise the bow.</summary>
    public bool Aim;

    /// <summary>Hold to draw (while aiming); letting go looses the arrow.</summary>
    public bool Draw;

    /// <summary>Where to aim: world yaw (radians about +Y, 0 down +Z) and pitch (radians, up positive).</summary>
    public float AimYaw, AimPitch;
}

/// <summary>An arrow in flight or stuck where it landed. Moved by <see cref="ArrowSystem"/>; its model points along +Y.</summary>
[SceneName("wildwood.arrow")]
public struct Arrow : IComponent
{
    /// <summary>Velocity (m/s); zero once it is stuck.</summary>
    public Vector3 Velocity;

    /// <summary>Gravity on it (m/s²).</summary>
    public float Gravity;

    /// <summary>Damage on a hit.</summary>
    public float Damage;

    /// <summary>Seconds until it is removed.</summary>
    public float Life;

    /// <summary>Whether it has landed.</summary>
    public bool Stuck;
}

/// <summary>What the creature is doing.</summary>
public enum CreatureMood
{
    /// <summary>Walking its route and grazing at its stops.</summary>
    Calm,

    /// <summary>Heard or saw the hunter: head up, standing still.</summary>
    Alert,

    /// <summary>Galloping along its route.</summary>
    Fleeing,

    /// <summary>Hit and fallen.</summary>
    Down,
}

/// <summary>
/// A wild animal the hunter tracks: it walks a route of <see cref="RoutePoint"/>s in the level and grazes at their stops,
/// startles when the hunter runs near, and falls when its health runs out. The tuning fields are the prefab's, edited in
/// the Inspector. Moved by <see cref="CreatureSystem"/>.
/// </summary>
[SceneName("wildwood.creature")]
public struct Creature : IComponent
{
    /// <summary>Walking and galloping speed (m/s).</summary>
    public float WalkSpeed, GallopSpeed;

    /// <summary>How fast it turns to its way (1/s).</summary>
    public float TurnRate;

    /// <summary>It hears a running hunter within this distance (m), and notices any hunter within <see cref="NoticeDistance"/>.</summary>
    public float HearingDistance, NoticeDistance;

    /// <summary>Seconds it stays alert before it settles (or bolts if the hunter is still close).</summary>
    public float AlertSeconds;

    /// <summary>Seconds it gallops once it bolts.</summary>
    public float FleeSeconds;

    /// <summary>The body for arrow hits: a capsule along the creature's facing, centred <see cref="BodyHeight"/> above its feet.</summary>
    public float BodyHeight, BodyLength, BodyRadius;

    /// <summary>
    /// How far (degrees) it rolls onto its side when it falls, over <see cref="FallSeconds"/>. The death clip plays on top;
    /// 0 when the clip itself lays the body down.
    /// </summary>
    public float FallRoll, FallSeconds;

    /// <summary>What it is doing now.</summary>
    public CreatureMood Mood;

    /// <summary>Seconds in the current mood (or left at the current stop).</summary>
    public float Timer;

    /// <summary>The route point it is walking to.</summary>
    public Entity Target;

    /// <summary>Its current speed (m/s).</summary>
    public float Speed;
}

/// <summary>Health of anything that can be hurt.</summary>
[SceneName("wildwood.health")]
public struct Health : IComponent
{
    /// <summary>Current health; 0 is down.</summary>
    public float Current;

    /// <summary>Full health.</summary>
    public float Max;
}

/// <summary>
/// A stop on a creature's route, placed in the level. Routes are chains: each point names the next. A creature waits
/// <see cref="Wait"/> seconds at a point (grazing if <see cref="Graze"/>) before it walks on.
/// </summary>
[SceneName("wildwood.route-point")]
public struct RoutePoint : IComponent
{
    /// <summary>The next point (none: the route ends here and the creature stays).</summary>
    public Entity Next;

    /// <summary>Seconds it stays here.</summary>
    public float Wait;

    /// <summary>Whether it grazes while it waits.</summary>
    public bool Graze;
}

/// <summary>
/// On a creature's linked prefab instance (its link root, in the level): the route point it starts walking to. Linked
/// prefabs have no per-instance overrides (D-043), so the per-instance value lives on the link root.
/// </summary>
[SceneName("wildwood.creature-route")]
public struct CreatureRoute : IComponent
{
    /// <summary>The first route point.</summary>
    public Entity Start;
}

/// <summary>
/// A point along the trail, placed in the level in order. The autopilot (smoke flow, tests) follows them from track to
/// track; a game could use them for a guide line or a companion's route.
/// </summary>
[SceneName("wildwood.trail-point")]
public struct TrailPoint : IComponent
{
    /// <summary>The order along the trail (lowest at the start).</summary>
    public int Order;
}

/// <summary>What a track is (the client picks its sound and hint styling from it).</summary>
public enum TrackKind
{
    /// <summary>Hoofprints in soft ground.</summary>
    Hoofprints,

    /// <summary>A freshly broken branch.</summary>
    BrokenBranch,

    /// <summary>A call heard from ahead (plays at the creature).</summary>
    Call,

    /// <summary>The place the trail leads to: reaching it ends the tracking.</summary>
    Clearing,
}

/// <summary>
/// A sign the hunter follows, on a placed track instance's link root (so each placement has its own order and hint).
/// The hunter finds the lowest unfound <see cref="Order"/> by coming within <see cref="Radius"/> of it.
/// </summary>
[SceneName("wildwood.track")]
public struct Track : IComponent
{
    /// <summary>The order along the trail (lowest first).</summary>
    public int Order;

    /// <summary>What it is.</summary>
    public TrackKind Kind;

    /// <summary>How close (m) the hunter has to come to find it.</summary>
    public float Radius;

    /// <summary>The line shown when it is found.</summary>
    public string? Hint;

    /// <summary>Whether the hunter has found it.</summary>
    public bool Found;
}

/// <summary>Where the hunt stands.</summary>
public enum HuntPhase
{
    /// <summary>Following the tracks.</summary>
    Tracking,

    /// <summary>At the clearing: the creature is in sight range.</summary>
    Stalking,

    /// <summary>The creature is down: the camera holds on it.</summary>
    Fallen,

    /// <summary>Fading to black.</summary>
    Fading,

    /// <summary>"The End": waits for a restart.</summary>
    End,
}

/// <summary>What happened in the hunt, for the client's sounds and HUD and for checks.</summary>
public enum HuntEventKind
{
    /// <summary>A track was found (<see cref="HuntEvent.Entity"/> is its link root).</summary>
    TrackFound,

    /// <summary>An arrow was loosed.</summary>
    Shot,

    /// <summary>An arrow hit the creature.</summary>
    Hit,

    /// <summary>An arrow landed in the ground or a tree.</summary>
    Miss,

    /// <summary>The creature startled.</summary>
    Startled,

    /// <summary>The creature fell.</summary>
    Fell,
}

/// <summary>One hunt event: what, where and who.</summary>
public readonly record struct HuntEvent(HuntEventKind Kind, Vector3 Position, Entity Entity);
