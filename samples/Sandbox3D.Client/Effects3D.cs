using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>
/// M9 effects for the 3D sandbox (client only): sparks where a shot ball hits something, a glowing fountain over the
/// goal zone, and an animated robot (assets/robot.glb, CC0 by Quaternius) whose right hand carries a light trail. F8
/// cycles the robot's clips with a crossfade.
/// M16: the robot's walk and run fire <c>footstep</c> animation events (the walk's from assets/robot.anim.data.json,
/// the run's added in code), and each one kicks up a lit, fogged dust puff under the lower foot.
/// </summary>
internal static class Effects3D
{
    public static readonly Vector3 RobotPosition = new(0, 0, 6);

    public static void Add(App app)
    {
        var next = app.Resources.Get<InputActions>().Button("next-clip").Bind(Key.F8);
        app.OnStartup(a => Setup(a, next));
    }

    private static void Setup(App app, InputAction next)
    {
        var world = app.World;
        var particles = app.Resources.Get<Particles>();
        var models = app.Resources.Get<Models>();

        // Impacts: one world-space emitter that only emits on request, at each hit point.
        var sparks = world.CreateEntity(new Transform3D(), new ParticleEmitter
        {
            PlayOnStart = false,
            Loop = false,
            Rate = 0,
            MaxParticles = 600,
            Shape = ParticleShape.Sphere,
            Radius = 0.05f,
            Speed = new ParticleRange(2f, 6f),
            Lifetime = new ParticleRange(0.3f, 0.7f),
            Size = new ParticleRange(0.06f, 0.14f),
            Gravity = new Vector3(0, -9.8f, 0),
            Drag = 1f,
            ColorOverLifetime = ColorGradient.Three(new Color(255, 250, 200), new Color(255, 170, 40), 0.35f, new Color(200, 40, 10, 0)),
            Look = ParticleLook.Soft,
            Blend = ParticleBlend.Additive,
        });
        app.AddSystem(Phase.FixedUpdate, new ImpactSystem(particles, sparks, app.Resources.Get<CollisionEvents3D>(), app.Resources.Get<PhysicsWorld3D>()));

        // A looping fountain over the goal zone (alpha-blended, sorted back to front).
        world.CreateEntity(new Transform3D(Sandbox3D.SandboxPlugin.GoalCenter + new Vector3(0, -1, 0)), new ParticleEmitter
        {
            Rate = 60,
            Prewarm = true,
            MaxParticles = 300,
            Shape = ParticleShape.Cone,
            ConeAngle = 12,
            Radius = 0.3f,
            Speed = new ParticleRange(4f, 5.5f),
            Lifetime = new ParticleRange(1.2f, 1.6f),
            Size = new ParticleRange(0.3f, 0.5f),
            Gravity = new Vector3(0, -6f, 0),
            AngularVelocity = new ParticleRange(-90, 90),
            ColorOverLifetime = ColorGradient.Three(new Color(220, 255, 230), new Color(60, 230, 120), 0.5f, new Color(20, 140, 60, 0)),
            SizeOverLifetime = ParticleCurve.Linear(0.6f, 1.4f),
            Look = ParticleLook.Soft,
        });

        // The robot: one model asset (every robot could share it) and its clips from the same file.
        Model model;
        ModelAnimations clips;
        try
        {
            model = models.Load("robot.glb");
            clips = models.LoadAnimations("robot.glb");
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
        {
            app.Log.LogWarning("No robot: {Message}", e.Message);
            return;
        }
        var names = new string[models.ClipCount(clips)];
        for (var i = 0; i < names.Length; i++) names[i] = models.ClipName(clips, i) ?? "";
        app.Log.LogInformation("robot.glb clips: {Clips}", string.Join(", ", names));
        // Start walking (in place), so the footstep events show from the first second; F8 moves on to the other clips.
        var start = Array.FindIndex(names, n => n.EndsWith("Walking", StringComparison.OrdinalIgnoreCase));
        if (start < 0) start = Math.Max(0, Array.FindIndex(names, n => n.Contains("Dance", StringComparison.OrdinalIgnoreCase)));

        // Footsteps: the walk's come from the event table beside the model; the run's are added here, half a cycle apart.
        var animators = app.Resources.Get<Animators>();
        if (Array.Find(names, n => n.EndsWith("Running", StringComparison.OrdinalIgnoreCase)) is { } run)
        {
            animators.AddEvent(clips, run, "footstep", 0f, normalized: true);
            animators.AddEvent(clips, run, "footstep", 0.5f, normalized: true);
        }

        // Dust: lit by the sun, ambient and nearby point lights, and fading into the fog with distance (M16).
        var dust = world.CreateEntity(new Transform3D(), new ParticleEmitter
        {
            PlayOnStart = false,
            Loop = false,
            Rate = 0,
            MaxParticles = 200,
            Shape = ParticleShape.Sphere,
            Radius = 0.12f,
            Speed = new ParticleRange(0.3f, 0.9f),
            Lifetime = new ParticleRange(0.6f, 1.1f),
            Size = new ParticleRange(0.45f, 0.8f),
            Gravity = new Vector3(0, 0.4f, 0),
            Drag = 2f,
            Tint = new Color(150, 120, 90),
            AlphaOverLifetime = ParticleCurve.Linear(0.8f, 0f),
            SizeOverLifetime = ParticleCurve.Linear(0.6f, 1.6f),
            Look = ParticleLook.Soft,
            Lighting = ParticleLighting.Lit | ParticleLighting.Fog,
        });

        var robot = world.CreateEntity(
            new Transform3D(RobotPosition, Quaternion.CreateFromYawPitchRoll(0.6f, 0, 0), new Vector3(0.8f)),
            new ModelRenderer(model),
            new Animator(clips, names.Length > 0 ? names[start] : null) { CrossFade = 0.3f });

        // Something on the right hand: a child whose local transform follows the bone every frame, trailing sparkles.
        var hand = world.CreateEntity(new Transform3D(), new ParticleEmitter
        {
            Rate = 50,
            MaxParticles = 120,
            Speed = new ParticleRange(0.6f, 1.2f),
            Shape = ParticleShape.Sphere,
            Radius = 0.15f,
            Lifetime = new ParticleRange(0.6f, 0.9f),
            Size = new ParticleRange(0.5f, 0.8f),
            ColorOverLifetime = ColorGradient.Linear(new Color(120, 230, 255), new Color(30, 90, 255, 0)),
            SizeOverLifetime = ParticleCurve.Linear(1f, 0.3f),
        });
        robot.AddChild(hand);

        app.AddSystem(Phase.Update, new RobotSystem(robot, hand, names, start, next, animators, app.Resources.Get<Draw>(), app.Resources.Get<Window>()),
            SystemOrder.Late + 10); // after AnimatorSystem (Late) has posed the robot this frame
        app.AddSystem(Phase.Update, new FootstepSystem(robot, dust, animators, particles), SystemOrder.Late + 10); // reads this frame's events
    }
}

/// <summary>Sparks where a fast shot ball (a bullet body) starts touching anything.</summary>
internal sealed class ImpactSystem(Particles particles, Entity sparks, CollisionEvents3D events, PhysicsWorld3D physics) : GameSystem
{
    private const float MinSpeed = 3f;
    private const float BallRadius = 0.3f;

    protected override void OnUpdate()
    {
        foreach (ref readonly var contact in events.Begin)
        {
            // The normal points from A to B: the hit point is the ball's surface towards the other body.
            if (IsBall(contact.A)) Hit(contact.A, contact.Normal);
            else if (IsBall(contact.B)) Hit(contact.B, -contact.Normal);
        }
    }

    private static bool IsBall(Entity e) => e.IsAlive && e.TryGet<RigidBody3D>(out var body) && body.Bullet;

    private void Hit(Entity ball, Vector3 towardsOther)
    {
        var speed = physics.GetVelocity(ball).Length();
        if (speed < MinSpeed) return;
        var at = ball.Get<Transform3D>().Position + towardsOther * BallRadius;
        particles.Emit(sparks, Math.Clamp((int)(speed * 2), 8, 40), at);
    }
}

/// <summary>
/// A dust puff under the robot's lower foot on each <c>footstep</c> animation event; M17: the hero's too, whose
/// events come from its animation graph's locomotion blend tree (one footstep per contact, from the heaviest clip).
/// </summary>
internal sealed class FootstepSystem(Entity robot, Entity dust, Animators animators, Particles particles) : GameSystem
{
    private int _left = -2, _right = -2;

    /// <summary>Footsteps so far (shown in the robot label).</summary>
    public static int Count;

    protected override void OnUpdate()
    {
        foreach (ref readonly var e in animators.Events)
        {
            var who = e.Entity;
            if (e.Name != "footstep" || (who != robot && !(who.IsAlive && who.Has<Sandbox3D.Hero>()))) continue;
            if (who == robot) Count++;
            // Every robot shares the model, so the foot bones have the same indices.
            if (_left == -2 && animators.BoneCount(who) > 0) (_left, _right) = (animators.FindBone(who, "Foot.L"), animators.FindBone(who, "Foot.R"));
            var at = who.Get<Transform3D>().Position;
            if (animators.TryGetBoneMatrix(who, _left, out var l) && animators.TryGetBoneMatrix(who, _right, out var r))
                at = l.Translation.Y < r.Translation.Y ? l.Translation : r.Translation;
            particles.Emit(dust, who == robot ? 14 : 8, at with { Y = Math.Max(at.Y, 0.05f) });
        }
    }
}

/// <summary>Moves the hand attachment onto the robot's hand bone, cycles clips on F8, and shows the clip name.</summary>
internal sealed class RobotSystem(Entity robot, Entity hand, string[] clips, int start, InputAction next, Animators animators, Draw draw, Window window) : GameSystem
{
    private const string HandBone = "Palm2.R"; // the robot's right palm

    private int _clip = start;
    private int _handBone = -2;
    private string _label = "";
    private int _steps = -1;

    protected override void OnUpdate()
    {
        if (!robot.IsAlive || clips.Length == 0) return;
        if (next.WasPressed)
        {
            _clip = (_clip + 1) % clips.Length;
            animators.Play(robot, clips[_clip]);
        }
        if (_label.Length == 0 || next.WasPressed || _steps != FootstepSystem.Count)
        {
            _steps = FootstepSystem.Count;
            _label = $"F8: next robot clip ({_clip + 1}/{clips.Length}: {clips[_clip]})   footsteps: {_steps}";
        }
        var k = window.ContentScale;
        draw.Screen.Text(_label, new Vector2(10 * k, window.Height - HudSystem.HelpBarHeight(window) - 26 * k), 20 * k, Color.OffWhite); // above the help bar

        if (_handBone == -2 && animators.BoneCount(robot) > 0) _handBone = animators.FindBone(robot, HandBone);
        if (_handBone >= 0 && hand.IsAlive && animators.TryGetBoneLocalMatrix(robot, _handBone, out var m)
            && Matrix4x4.Decompose(m, out var scale, out var rotation, out var position))
            hand.Get<Transform3D>() = new Transform3D(position, rotation); // the bone's own scale would scale the emitter shape
    }
}
