using System.Numerics;
using Yeti;
using Yeti.Animation;
using Yeti.Physics3D;
using Yeti.Transforms;

namespace Sandbox3D;

/// <summary>
/// M17: the static obstacle course on the left of the sandbox (a ramp up to a deck, steps down from it) and a moving,
/// turning platform next to the deck. Shared, so the server simulates the same course.
/// </summary>
public static class Course
{
    /// <summary>The deck's top, in meters.</summary>
    public const float DeckHeight = 1.2f;

    /// <summary>The deck: x -12.5..-9.5, z 1.5..4.5.</summary>
    public static readonly Vector3 DeckCenter = new(-11f, DeckHeight / 2, 3f), DeckSize = new(3f, DeckHeight, 3f);

    /// <summary>Where the ramp meets the ground (it rises towards -X to the deck's edge at x = -9.5).</summary>
    public const float RampFootX = -5.5f;

    /// <summary>Where the hero starts: at the foot of the ramp, facing it.</summary>
    public static readonly Vector3 HeroSpawn = new(-3.5f, 0f, 3f);

    /// <summary>The moving platform's path: its center swings ±<see cref="PlatformTravel"/> along Z around this point.</summary>
    public static readonly Vector3 PlatformCenter = new(-11f, 0.95f, 8.2f), PlatformTravel = new(0f, 0f, 1.8f);

    /// <summary>The platform's size (its top is at 1.1 m, just below the deck).</summary>
    public static readonly Vector3 PlatformSize = new(2.5f, 0.3f, 2.5f);

    /// <summary>Spawns the ramp, the deck, four steps and the moving platform.</summary>
    public static void Spawn(World world)
    {
        // The ramp: a thin box whose top runs from the ground at RampFootX up to the deck's edge. Its rotation lives on
        // the transform (not the collider), so the client's box mesh turns with it.
        var rise = DeckHeight;
        var run = (DeckCenter.X + DeckSize.X / 2) - RampFootX; // -4: towards -X
        var slope = MathF.Atan2(rise, -run);
        var length = MathF.Sqrt(run * run + rise * rise) + 0.2f; // runs 0.2 m into the deck, so there's no seam
        var tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -slope);
        var normal = Vector3.Transform(Vector3.UnitY, tilt);
        var along = Vector3.Transform(-Vector3.UnitX, tilt); // up the ramp
        var topMiddle = new Vector3(RampFootX + run / 2, rise / 2, DeckCenter.Z) + along * 0.1f;
        world.CreateEntity(new Transform3D(topMiddle - normal * 0.1f, tilt), RigidBody3D.Static, Collider3D.Box(new Vector3(length, 0.2f, DeckSize.Z)));

        world.CreateEntity(new Transform3D(DeckCenter), RigidBody3D.Static, Collider3D.Box(DeckSize));

        // Steps down from the deck towards -Z: 0.24 m each (below the controllers' 0.3 m step height), 0.5 m deep.
        for (var i = 1; i <= 4; i++)
        {
            var height = DeckHeight - 0.24f * i;
            var z = DeckCenter.Z - DeckSize.Z / 2 - 0.25f - 0.5f * (i - 1);
            world.CreateEntity(new Transform3D(new Vector3(DeckCenter.X, height / 2, z)), RigidBody3D.Static,
                Collider3D.Box(new Vector3(DeckSize.X, height, 0.5f)));
        }

        // The platform: kinematic, moved by PlatformSystem through its velocity, so controllers standing on it ride it.
        world.CreateEntity(new Transform3D(PlatformCenter), RigidBody3D.Kinematic, Collider3D.Box(PlatformSize),
            new MovingPlatform { Center = PlatformCenter, Travel = PlatformTravel, Period = 8f, Spin = 0.6f }).EnableInterpolation();
    }
}

/// <summary>A kinematic body that swings along <see cref="Travel"/> and spins about +Y (<see cref="PlatformSystem"/>).</summary>
public struct MovingPlatform : IComponent
{
    /// <summary>The middle of the swing.</summary>
    public Vector3 Center;

    /// <summary>Half the swing: the platform goes from <c>Center - Travel</c> to <c>Center + Travel</c>.</summary>
    public Vector3 Travel;

    /// <summary>Seconds for one swing there and back.</summary>
    public float Period;

    /// <summary>Spin about +Y, radians per second.</summary>
    public float Spin;
}

/// <summary>
/// Before the physics step, sets each platform's velocity so the step carries it to where its swing puts it at the end of
/// this tick (correcting any drift), and its spin. Time comes from the fixed tick count, so it's deterministic.
/// </summary>
public sealed class PlatformSystem(PhysicsWorld3D physics) : QuerySystem<Transform3D, MovingPlatform>
{
    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        var next = (App.Time.FixedTick + 1) * App.Time.FixedDelta;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var p = ref chunk.Span2[i];
                var goal = p.Center + p.Travel * (float)Math.Sin(next * Math.Tau / p.Period);
                var entity = chunk.Entities[i];
                physics.SetVelocity(entity, (goal - chunk.Span1[i].Position) / Delta);
                physics.SetAngularVelocity(entity, new Vector3(0, p.Spin, 0));
            }
    }
}

/// <summary>
/// One fixed step of the hero's controls. The client fills it from its input actions and camera; a server would fill
/// it from the player's network command; tests and scripted runs write it directly. <see cref="HeroSystem"/> consumes
/// the presses.
/// </summary>
public struct HeroInput : IComponent
{
    /// <summary>The direction to move on the ground, world X and Z, length 0..1.</summary>
    public Vector2 Move;

    /// <summary>Walk instead of run.</summary>
    public bool Walk;

    /// <summary>Jump was pressed this step.</summary>
    public bool Jump;

    /// <summary>Wave was pressed this step.</summary>
    public bool Wave;
}

/// <summary>The hero's own motion state: a character controller moved by <see cref="HeroSystem"/>.</summary>
public struct Hero : IComponent
{
    /// <summary>The hero's own velocity in m/s, without what a platform adds.</summary>
    public Vector3 Velocity;

    /// <summary>Seconds left of the current wave.</summary>
    public float WaveLeft;
}

/// <summary>
/// The hero: runs (or walks) where <see cref="HeroInput"/> points, turns to face the way it goes, jumps with coyote time
/// and buffering (<see cref="JumpAssist3D"/>), falls with gravity, rides platforms and leaves them with their speed.
/// Writes the hero's <see cref="AnimationParameters"/> (<c>speed</c>, <c>grounded</c>, <c>jump</c>, <c>wave</c> and
/// <c>waveWeight</c>), which the client's animation graph reads. Runs after the physics step, so the platforms are
/// where this step put them. Shared: it needs nothing from the client and runs the same on a server.
/// </summary>
public sealed class HeroSystem(PhysicsWorld3D physics) : QuerySystem<Transform3D, Hero, HeroInput>
{
    /// <summary>Run and walk speeds (meters per second) and the acceleration toward them on the ground and in the air.</summary>
    public const float RunSpeed = 4.5f, WalkSpeed = 1.6f, GroundAccel = 30f, AirAccel = 8f;
    /// <summary>Gravity, jump launch speed and terminal fall speed (meters per second), and how fast the hero turns to face its movement (per second).</summary>
    public const float Gravity = 20f, JumpSpeed = 7.5f, MaxFall = 25f, TurnRate = 12f;
    /// <summary>How long a wave lasts, and how long its animation layer takes to fade in and out, in seconds.</summary>
    public const float WaveSeconds = 1.8f, WaveFade = 0.25f;

    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                Step(chunk.Entities[i], ref chunk.Span1[i], ref chunk.Span2[i], ref chunk.Span3[i]);
    }

    private void Step(Entity entity, ref Transform3D transform, ref Hero hero, ref HeroInput input)
    {
        entity.TryGet<CharacterControllerState3D>(out var before); // added by the first physics step
        ref var assist = ref entity.Get<JumpAssist3D>();

        // Ground speed eases towards what the stick asks for, quickly on the ground and slowly in the air.
        var move = input.Move.LengthSquared() > 1f ? Vector2.Normalize(input.Move) : input.Move;
        var want = new Vector3(move.X, 0, move.Y) * (input.Walk ? WalkSpeed : RunSpeed);
        var ground = hero.Velocity with { Y = 0 };
        var change = want - ground;
        var maxChange = (before.IsGrounded ? GroundAccel : AirAccel) * Delta;
        if (change.Length() > maxChange) change *= maxChange / change.Length();
        ground += change;

        var vy = hero.Velocity.Y;
        var jumped = assist.Update(before.IsGrounded, input.Jump, Delta);
        if (jumped)
        {
            vy = JumpSpeed;
            ground += before.PlatformVelocity with { Y = 0 }; // leave a moving platform with its speed
        }
        else if (before.IsGrounded) vy = 0f;
        else vy = MathF.Max(vy - Gravity * Delta, -MaxFall);

        var flags = physics.Move(entity, new Vector3(ground.X, vy, ground.Z) * Delta);
        entity.TryGet<CharacterControllerState3D>(out var after);
        if ((flags & CollisionFlags3D.Above) != 0 && vy > 0) vy = 0f; // bumped a ceiling
        if (after.JustLeftGround && !jumped) ground += before.PlatformVelocity with { Y = 0 }; // walked off a platform
        hero.Velocity = new Vector3(ground.X, vy, ground.Z);

        // Face the way the stick points (Move may have turned the hero with a platform already).
        if (want.LengthSquared() > 0.01f)
        {
            var facing = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(want.X, want.Z), 0, 0);
            transform.Rotation = Quaternion.Slerp(transform.Rotation, facing, 1f - MathF.Exp(-TurnRate * Delta));
        }

        if (input.Wave)
        {
            hero.WaveLeft = WaveSeconds;
            entity.SetAnimationTrigger("wave");
        }
        hero.WaveLeft = MathF.Max(hero.WaveLeft - Delta, 0f);
        var waved = WaveSeconds - hero.WaveLeft;

        // The animation graph's inputs: the speed over the ground (what a platform adds doesn't count), whether it
        // stands, a trigger per jump and wave, and the wave layer's weight, faded in and out here so the layer doesn't pop.
        ref var anim = ref entity.Get<AnimationParameters>();
        anim.SetFloat("speed", ((after.Velocity - after.PlatformVelocity) with { Y = 0 }).Length());
        anim.SetBool("grounded", after.IsGrounded);
        if (jumped) anim.SetTrigger("jump");
        anim.SetFloat("waveWeight", hero.WaveLeft > 0 ? MathF.Min(Math.Clamp(waved / WaveFade, 0f, 1f), Math.Clamp(hero.WaveLeft / WaveFade, 0f, 1f)) : 0f);

        input.Jump = input.Wave = false; // presses are consumed; Move is held until the next write

        if (transform.Position.Y < SandboxPlugin.KillY) Respawn(entity, ref hero);
    }

    /// <summary>Back to the start, at rest.</summary>
    public static void Respawn(Entity entity, ref Hero hero)
    {
        entity.Teleport(entity.Get<Transform3D>() with { Position = Course.HeroSpawn, Rotation = Quaternion.CreateFromYawPitchRoll(-MathF.PI / 2, 0, 0) });
        hero.Velocity = Vector3.Zero;
    }

    /// <summary>Spawns the hero at <see cref="Course.HeroSpawn"/>, 1.8 m tall, facing the ramp.</summary>
    public static Entity Spawn(World world)
    {
        var hero = world.CreateEntity(
            new Transform3D(Course.HeroSpawn, Quaternion.CreateFromYawPitchRoll(-MathF.PI / 2, 0, 0), new Vector3(SandboxPlugin.HeroScale)),
            // The entity's origin is at the feet, so the capsule sits half its height above it.
            CharacterController3D.Capsule(0.4f, 1.8f) with { Offset = new Vector3(0, 0.9f, 0), Category = SandboxPlugin.CharacterCategory },
            new Hero(), new HeroInput(), new JumpAssist3D());
        hero.Add(new AnimationParameters());
        return hero.EnableInterpolation();
    }
}
