using System.Numerics;
using Sandbox3D;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>
/// M18 <c>--ragdoll</c>: shoot the hero to ragdoll it. The camera follows the hero; F (or the script: a shot at 1 s, a
/// get-up at 5 s, every 6 s) fires from the camera at its chest, which turns it into a ragdoll (<see cref="Ragdolls"/>)
/// driving the skinned robot; F again, or the script, gets it up: the bodies go and the model blends back to its
/// animation where the ragdoll lies. The robot's profile is below: its feet hang off the root bone (an IK-target rig),
/// so they hang from the shins here.
/// </summary>
internal static class RagdollDemo
{
    public static void Add(App app, string[] args)
    {
        if (!args.Contains("--ragdoll")) return;
        var view = app.Resources.Get<CharacterView>();
        view.Follow = true;
        var shoot = app.Resources.Get<InputActions>().Button("ragdoll.shoot").Bind(Key.F);
        app.AddSystem(Phase.FixedUpdate, new ShootSystem(view, shoot));
        app.AddSystem(Phase.Update, new QuietIKSystem(view)); // after HeroLookSystem: no IK on a ragdoll
    }

    /// <summary>The robot's bodies (world units: the hero is drawn at half the model's size).</summary>
    public static readonly RagdollProfile Robot = new()
    {
        TotalMass = 60f,
        Mask = ~SandboxPlugin.CharacterCategory, // not the characters' controllers, so the hero's capsule doesn't fight it
        FollowRoot = false, // the hero's controller stays where it stood; the bodies fall beside it
        Bones =
        [
            new RagdollBone("Hips") { Tail = "Abdomen", Radius = 0.16f },
            new RagdollBone("Abdomen") { Tail = "Torso", Radius = 0.15f },
            new RagdollBone("Torso") { Tail = "Neck", Radius = 0.2f },
            new RagdollBone("Head") { Shape = RagdollShape.Sphere, Radius = 0.15f, Length = 0.3f, MaxSwing = 30f },
            new RagdollBone("UpperArm.L") { Radius = 0.07f },
            new RagdollBone("LowerArm.L") { Radius = 0.07f, MaxSwing = 60f, MinAngle = -10f, MaxAngle = 10f },
            new RagdollBone("UpperArm.R") { Radius = 0.07f },
            new RagdollBone("LowerArm.R") { Radius = 0.07f, MaxSwing = 60f, MinAngle = -10f, MaxAngle = 10f },
            new RagdollBone("UpperLeg.L") { Parent = "Hips", Radius = 0.09f },
            new RagdollBone("LowerLeg.L") { Tail = "Foot.L", Radius = 0.08f, MaxSwing = 60f, MinAngle = -10f, MaxAngle = 10f },
            new RagdollBone("Foot.L") { Parent = "LowerLeg.L", Shape = RagdollShape.Sphere, Radius = 0.08f, Length = 0.12f, MaxSwing = 20f },
            new RagdollBone("UpperLeg.R") { Parent = "Hips", Radius = 0.09f },
            new RagdollBone("LowerLeg.R") { Tail = "Foot.R", Radius = 0.08f, MaxSwing = 60f, MinAngle = -10f, MaxAngle = 10f },
            new RagdollBone("Foot.R") { Parent = "LowerLeg.R", Shape = RagdollShape.Sphere, Radius = 0.08f, Length = 0.12f, MaxSwing = 20f },
        ],
    };

    /// <summary>F (or the script) shoots the hero from the camera, or gets it up again.</summary>
    private sealed class ShootSystem(CharacterView view, InputAction shoot) : GameSystem
    {
        private Query<Transform3D, Camera3D> _cameras = null!;
        private double _next = 1.0;
        private bool _down;

        protected override void OnAttach() => _cameras = World.Query<Transform3D, Camera3D>();

        protected override void OnUpdate()
        {
            var hero = view.Hero;
            var ragdolls = Resources.Get<Ragdolls>();
            if (!hero.IsAlive || Resources.Get<Animators>().BoneCount(hero) == 0) return;
            var scripted = App.Time.FixedElapsed >= _next;
            if (!shoot.WasPressedFixed && !scripted) return;
            _next = App.Time.FixedElapsed + (_down ? 1.0 : 4.0);
            if (!ragdolls.IsActive(hero))
            {
                var chest = hero.Get<Transform3D>().Position + new Vector3(0, 1.2f, 0);
                var from = Shooter() ?? chest + new Vector3(0, 0.5f, 5f);
                var impulse = Vector3.Normalize(chest - from) * 140f + new Vector3(0, 20f, 0);
                _down = ragdolls.Activate(hero, impulse, chest, Robot, blendIn: 0.05f);
            }
            else if (ragdolls.TryGetInfo(hero, out var info))
            {
                // Get up where the ragdoll lies, facing away from where its head fell (the game's choice).
                var at = new Vector3(info.RootPosition.X, hero.Get<Transform3D>().Position.Y, info.RootPosition.Z);
                var facing = info.HeadDirection == Vector3.Zero ? hero.Get<Transform3D>().Rotation
                    : Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-info.HeadDirection.X, -info.HeadDirection.Z));
                ragdolls.Deactivate(hero, blendOut: 0.6f, position: at, rotation: facing);
                _down = false;
            }
        }

        private Vector3? Shooter()
        {
            foreach (var chunk in _cameras.Chunks)
                for (var i = 0; i < chunk.Length; i++)
                    if (chunk.Span2[i].Projection == ProjectionMode.Perspective) return chunk.Span1[i].Position;
            return null;
        }
    }

    /// <summary>The hero's look-at and foot placement off while it is a ragdoll (IK would bend the driven limbs).</summary>
    private sealed class QuietIKSystem(CharacterView view) : GameSystem
    {
        protected override void OnUpdate()
        {
            if (!view.Hero.IsAlive || !Resources.Get<Ragdolls>().IsActive(view.Hero)) return;
            foreach (var goal in (ReadOnlySpan<Entity>)[view.FootLeft, view.FootRight])
                if (goal.IsAlive) goal.Get<TwoBoneIK>().Weight = 0f;
            if (view.Look.IsAlive) view.Look.Get<LookAtIK>().Weight = 0f;
        }
    }
}
