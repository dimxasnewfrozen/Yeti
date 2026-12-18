using System.Numerics;
using Yeti.Animation;
using Yeti.Transforms;

namespace Yeti.Physics3D.Tests;

/// <summary>
/// M18 ragdolls, headless: a procedural humanoid skeleton becomes bodies at the bones' poses, joined with swing-twist
/// and hinge joints whose limits start centred on the pose; it stays together and settles over many steps; the impulse
/// lands; activation reads the skeleton from a pose source; deactivation and deleted characters clean up. Also root
/// motion moving a character controller.
/// </summary>
public sealed class RagdollTests
{
    // A 1.8 m humanoid standing at the origin, bones in the T-pose, every bone's rotation the identity.
    private static readonly (string Name, int Parent, Vector3 Head)[] Skeleton =
    [
        ("Root", -1, Vector3.Zero),
        ("Hips", 0, new(0, 1f, 0)),
        ("Spine", 1, new(0, 1.25f, 0)),
        ("Chest", 2, new(0, 1.5f, 0)),
        ("Head", 3, new(0, 1.65f, 0)),
        ("UpperArm.L", 3, new(0.2f, 1.5f, 0)),
        ("LowerArm.L", 5, new(0.5f, 1.5f, 0)),
        ("Hand.L", 6, new(0.78f, 1.5f, 0)),
        ("UpperArm.R", 3, new(-0.2f, 1.5f, 0)),
        ("LowerArm.R", 8, new(-0.5f, 1.5f, 0)),
        ("Hand.R", 9, new(-0.78f, 1.5f, 0)),
        ("UpperLeg.L", 1, new(0.1f, 0.95f, 0)),
        ("LowerLeg.L", 11, new(0.1f, 0.5f, 0)),
        ("Foot.L", 12, new(0.1f, 0.08f, 0)),
        ("UpperLeg.R", 1, new(-0.1f, 0.95f, 0)),
        ("LowerLeg.R", 14, new(-0.1f, 0.5f, 0)),
        ("Foot.R", 15, new(-0.1f, 0.08f, 0)),
    ];

    private static SkeletonDefinition Definition() => new(Skeleton.Select(b => b.Name).ToArray(), Skeleton.Select(b => b.Parent).ToArray());

    /// <summary>Each bone's world matrix for a character placed at <paramref name="world"/>.</summary>
    private static Matrix4x4[] Pose(Matrix4x4 world) => Skeleton.Select(b => Matrix4x4.CreateTranslation(b.Head) * world).ToArray();

    private static RagdollProfile Humanoid() => new()
    {
        TotalMass = 60f,
        Bones =
        [
            new RagdollBone("Hips") { Tail = "Spine", Radius = 0.14f },
            new RagdollBone("Spine") { Tail = "Chest", Radius = 0.13f },
            new RagdollBone("Chest") { Tail = "Head", Radius = 0.15f },
            new RagdollBone("Head") { Shape = RagdollShape.Sphere, Radius = 0.11f, Length = 0.2f },
            new RagdollBone("UpperArm.L") { Radius = 0.05f },
            new RagdollBone("LowerArm.L") { Radius = 0.045f, Joint = RagdollJoint.Hinge, HingeAxis = Vector3.UnitY, MinAngle = 0, MaxAngle = 140 },
            new RagdollBone("UpperArm.R") { Radius = 0.05f },
            new RagdollBone("LowerArm.R") { Radius = 0.045f, Joint = RagdollJoint.Hinge, HingeAxis = Vector3.UnitY, MinAngle = -140, MaxAngle = 0 },
            new RagdollBone("UpperLeg.L") { Radius = 0.07f },
            new RagdollBone("LowerLeg.L") { Radius = 0.055f, Joint = RagdollJoint.Hinge, HingeAxis = Vector3.UnitX, MinAngle = 0, MaxAngle = 140 },
            new RagdollBone("UpperLeg.R") { Radius = 0.07f },
            new RagdollBone("LowerLeg.R") { Radius = 0.055f, Joint = RagdollJoint.Hinge, HingeAxis = Vector3.UnitX, MinAngle = 0, MaxAngle = 140 },
        ],
    };

    private static Ragdolls R(App app) => app.Resources.Get<Ragdolls>();

    private static Matrix4x4 Placement => Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(2, 0, -1);

    private static Entity Character(App app) =>
        app.World.CreateEntity(new Transform3D(new Vector3(2, 0, -1), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f)));

    [Fact]
    public void Bodies_start_at_the_bones_and_joint_limits_start_centred_on_the_pose()
    {
        var app = Kit3D.NewApp();
        app.Ground();
        var character = Character(app);
        var pose = Pose(Placement);
        Assert.True(R(app).Activate(character, Definition(), pose, profile: Humanoid()));
        Assert.True(R(app).IsActive(character));
        Assert.True(app.Resources.Get<SkeletonPoses>().IsDriven(character));

        var bodies = new Entity[32];
        var count = R(app).GetBodies(character, bodies);
        Assert.Equal(12, count);
        var groups = new HashSet<int>();
        for (var i = 0; i < count; i++)
        {
            var body = bodies[i];
            var bone = body.Get<RagdollBody>().Bone;
            Assert.Equal(character, body.Get<RagdollBody>().Character);
            Assert.True(Vector3.Distance(pose[bone].Translation, body.Pos()) < 1e-4f, $"{Skeleton[bone].Name} at {body.Pos()}");
            groups.Add(body.Get<Collider3D>().Group);
        }
        Assert.Single(groups); // one ragdoll: its limbs never collide with each other
        Assert.NotEqual(0, groups.Single());

        app.Step();
        var shapes = new List<JointDebugShape3D>();
        Assert.Equal(11, app.Physics().GetJointDebugShapes(shapes));
        foreach (var shape in shapes)
        {
            Assert.True(Vector3.Distance(shape.AnchorA, shape.AnchorB) < 0.01f);
            if (shape.Type == JointType3D.SwingTwist) Assert.InRange(shape.Angle, -0.02f, 0.02f); // twist frames line up
            else Assert.InRange(shape.Angle, shape.Lower - 0.02f, shape.Upper + 0.02f); // the hinge starts inside its range
        }
    }

    [Fact]
    public void A_ragdoll_stays_together_and_settles_on_the_ground()
    {
        var app = Kit3D.NewApp();
        app.Ground();
        var character = Character(app);
        Assert.True(R(app).Activate(character, Definition(), Pose(Placement), new Vector3(30, 0, 0), new Vector3(2, 1.5f, -1), Humanoid()));
        var bodies = new Entity[32];
        var count = R(app).GetBodies(character, bodies);
        var shapes = new List<JointDebugShape3D>();
        var maxGap = 0f;
        for (var step = 0; step < 600; step++)
        {
            app.Step();
            app.Physics().GetJointDebugShapes(shapes);
            foreach (var shape in shapes) maxGap = Math.Max(maxGap, Vector3.Distance(shape.AnchorA, shape.AnchorB));
            for (var i = 0; i < count; i++)
            {
                var p = bodies[i].Pos();
                Assert.True(float.IsFinite(p.X + p.Y + p.Z), "a body went non-finite");
                Assert.True(p.Y > -0.15f, $"a body sank through the ground: {p}");
            }
        }
        Assert.True(maxGap < 0.1f, $"joints pulled apart by {maxGap} m");
        Assert.True(R(app).TryGetInfo(character, out var info));
        Assert.Equal(12, info.BodyCount);
        Assert.True(info.RootVelocity.Length() < 0.2f, $"still moving at {info.RootVelocity}");
        Assert.True(info.RootPosition.Y < 0.4f); // fell over
        Assert.True(info.RootPosition.X > 2f); // pushed along +X
        // The character follows its root body (for culling and attachments).
        Assert.True(Vector3.Distance(character.Get<Transform3D>().Position, info.RootPosition - new Vector3(0, 1, 0)) < 1e-3f, $"{character.Get<Transform3D>().Position} vs {info.RootPosition}");
    }

    [Fact]
    public void A_child_character_follows_its_ragdoll_through_its_parent()
    {
        var app = Kit3D.NewApp();
        app.Ground();
        // The character inside a placed, turned prefab instance: the same world placement as Character(app).
        var root = app.World.CreateEntity(new Transform3D(new Vector3(2, 0, -1), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f)));
        var character = app.World.CreateEntity(new Transform3D());
        root.AddChild(character);
        Assert.True(R(app).Activate(character, Definition(), Pose(Placement), new Vector3(30, 0, 0), new Vector3(2, 1.5f, -1), Humanoid()));
        app.Step(240);
        Assert.True(R(app).TryGetInfo(character, out var info));
        Assert.True(info.RootPosition.X > 2f);
        // Its world position follows the root body; its local one is relative to the (unmoved) instance root.
        Assert.True(Vector3.Distance(character.WorldPosition(), info.RootPosition - new Vector3(0, 1, 0)) < 1e-3f, $"{character.WorldPosition()} vs {info.RootPosition}");
        Assert.Equal(new Vector3(2, 0, -1), root.Get<Transform3D>().Position);
    }

    private sealed class FakeSource(SkeletonDefinition skeleton, Matrix4x4[] world) : ISkeletonPoseSource
    {
        public SkeletonDefinition? GetSkeleton(Entity entity) => skeleton;

        public bool TryGetBoneWorldMatrices(Entity entity, Span<Matrix4x4> output)
        {
            world.CopyTo(output);
            return true;
        }
    }

    [Fact]
    public void Activation_reads_the_pose_source_and_deactivation_cleans_up()
    {
        var app = Kit3D.NewApp();
        var poses = app.Resources.Get<SkeletonPoses>();
        var character = Character(app);
        Assert.False(R(app).Activate(character)); // no pose source (a server without animation)

        poses.Source = new FakeSource(Definition(), Pose(Placement));
        R(app).DefaultProfile = new RagdollProfile { MinBoneLength = 0.1f };
        Assert.True(R(app).Activate(character)); // automatic bodies: every bone at least 0.1 m long
        var bodyCount = app.Physics().BodyCount;
        app.Step();
        Assert.True(app.Physics().BodyCount > bodyCount - 1);
        var bodies = new Entity[32];
        var count = R(app).GetBodies(character, bodies);
        Assert.InRange(count, 8, 16);

        var keep = bodies[0];
        Assert.True(R(app).Deactivate(character, blendOut: 0.3f, position: new Vector3(4, 0, 4)));
        Assert.False(R(app).IsActive(character));
        Assert.False(keep.IsAlive);
        Assert.Equal(new Vector3(4, 0, 4), character.Get<Transform3D>().Position);
        Assert.True(poses.IsDriven(character)); // the client fades back to animation from the last pose

        // A character deleted while ragdolled takes its bodies with it.
        Assert.True(R(app).Activate(character));
        R(app).GetBodies(character, bodies);
        keep = bodies[0];
        character.Delete();
        app.Step();
        Assert.False(keep.IsAlive);
        Assert.Equal(0, R(app).Count);
    }

    [Fact]
    public void Root_motion_moves_a_character_controller_with_gravity_from_game_code()
    {
        var app = Kit3D.NewApp();
        app.Ground();
        var hero = app.World.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)),
            CharacterController3D.Capsule(0.4f, 1.8f) with { Offset = new Vector3(0, 0.9f, 0) },
            new RootMotion { Mode = RootMotionMode.Controller, ControllerVelocity = new Vector3(0, -2f, 0) });
        app.Step(2);
        Assert.True(hero.Get<CharacterControllerState3D>().IsGrounded);
        hero.Get<RootMotion>().Accumulate(new Vector3(0, 0, 1), MathF.PI / 2); // one metre forward (+X, as it faces), then turn
        app.Step();
        Assert.True(Vector3.Distance(new Vector3(1, 0, 0), hero.Pos()) < 0.02f, $"at {hero.Pos()}");
        Assert.True(MathF.Abs(Quaternion.Dot(Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), hero.Rot())) > 0.9999f);
        Assert.Equal(Vector3.Zero, hero.Get<RootMotion>().PendingPosition);
        Assert.True(hero.Get<CharacterControllerState3D>().IsGrounded); // gravity from ControllerVelocity keeps it down
    }
}
