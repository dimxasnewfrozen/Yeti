using System.Numerics;
using Yeti.Assets;
using Yeti.Combat;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// M18 animation building blocks, without a GPU (managed clips): root motion extracted from plain clips, crossfades,
/// graphs and blend trees (taken out of the pose, frame-rate independent, consumed per fixed step), retargeting between
/// two differently named and proportioned humanoid rigs, one-shot additive hit reactions, bones driven by bodies
/// (<see cref="SkeletonPoses"/>), and animation events opening hitbox windows at the same ticks as a server's timing data.
/// </summary>
public sealed class RootMotionRetargetTests : IDisposable
{
    // Root(0) -> Hips(1) -> Spine(2) -> Head(3).
    private static readonly string[] Bones = ["Root", "Hips", "Spine", "Head"];
    private static readonly int[] Parents = [-1, 0, 1, 2];
    private static readonly Vector3[] BindPositions = [Vector3.Zero, new(0, 1, 0), new(0, 1.5f, 0), new(0, 2, 0)];

    private static BonePose[] BindPose() => BindPositions.Select(p => new BonePose(p, Quaternion.Identity, Vector3.One)).ToArray();

    /// <summary>A 1 s clip at 60 keyframes per second; <paramref name="pose"/> gives the model-space pose at a time.</summary>
    private static BonePose[][] Clip(Func<float, BonePose[]> pose, float duration = 1f) =>
        Enumerable.Range(0, (int)MathF.Round(duration * 60) + 1).Select(f => pose(f / 60f)).ToArray();

    /// <summary>The whole rig moved forward (+Z) at <paramref name="speed"/>.</summary>
    private static BonePose[] Forward(float speed, float t) =>
        BindPose().Select(b => b with { Translation = b.Translation + new Vector3(0, 0, speed * t) }).ToArray();

    /// <summary>The whole rig turned about +Y by <paramref name="angle"/> around the origin.</summary>
    private static BonePose[] Turned(float angle)
    {
        var r = Quaternion.CreateFromAxisAngle(Vector3.UnitY, angle);
        return BindPose().Select(b => new BonePose(Vector3.Transform(b.Translation, r), r, Vector3.One)).ToArray();
    }

    private static readonly string[] ClipNames = ["Idle", "Walk", "Run", "Turn", "Punch"];

    private static AnimationClipsAsset Clips() => new()
    {
        Count = ClipNames.Length, Names = ClipNames,
        Managed = [Clip(_ => BindPose()), Clip(t => Forward(1f, t)), Clip(t => Forward(3f, t)), Clip(t => Turned(t * MathF.PI / 2)), Clip(_ => BindPose())],
        Durations = [1f, 1f, 1f, 1f, 1f], BoneCounts = [4, 4, 4, 4, 4], FileEvents = [[], [], [], [], []],
    };

    private sealed class ClipsLoader : IAssetLoader<AnimationClipsAsset>
    {
        public IReadOnlyList<string> Extensions => [".clips"];

        public AnimationClipsAsset LoadOnWorker(AssetLoadContext context) => Clips();
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "yeti-rm-" + Guid.NewGuid().ToString("N"));
    private readonly App _app = new(new AppConfig { DefaultPlugins = DefaultPlugins.None, FixedHz = 60 });
    private readonly AssetServer _assets;
    private readonly Animators _animators;
    private readonly ModelAnimations _clips;

    public RootMotionRetargetTests()
    {
        Directory.CreateDirectory(_root);
        _assets = new AssetServer(new AssetConfig { Root = _root, HotReload = false });
        _animators = new Animators(new Models(new Window("t", 8, 8), _assets));
        _assets.Register(new ClipsLoader(), replace: true);
        File.WriteAllText(Path.Combine(_root, "rig.clips"), "");
        _clips = ModelAnimations.FromAssetId(_assets.LoadNow<AnimationClipsAsset>("rig.clips"));
    }

    public void Dispose()
    {
        _assets.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private SkinInstance Character(out Entity entity, params object[] components)
    {
        entity = _app.World.CreateEntity(new Transform3D(Vector3.Zero), new RenderMatrix { Value = Matrix4x4.Identity });
        foreach (var c in components)
            switch (c)
            {
                case RootMotion r: entity.Add(r); break;
                case Animator a: entity.Add(a); break;
            }
        var instance = new SkinInstance
        {
            Owner = entity, Source = new ModelAsset(), Mode = SkinningMode.Gpu, BoneNames = Bones, Parents = Parents,
            Bind = BindPose(), Pose = BindPose(), Scratch = new BonePose[Bones.Length], Rows = new Vector4[Bones.Length * SkinningMath.RowsPerBone],
        };
        _animators.Track(instance);
        return instance;
    }

    private static void Close(Vector3 expected, Vector3 actual, float tolerance = 1e-3f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    /// <summary>Plays <paramref name="animator"/> over the given frame times; returns the root motion accumulated.</summary>
    private RootMotion Play(SkinInstance instance, Entity entity, ref Animator animator, IEnumerable<float> frames)
    {
        foreach (var dt in frames)
        {
            _animators.BeginFrame(dt);
            _animators.PoseInstance(instance, entity, ref animator, dt);
            Close(Vector3.Zero, instance.Pose[0].Translation); // the model plays in place
        }
        return entity.Get<RootMotion>();
    }

    private static IEnumerable<float> Frames(float dt, int count) => Enumerable.Repeat(dt, count);

    /// <summary>Uneven frame times (a seeded jitter) adding up to <paramref name="total"/>.</summary>
    private static IEnumerable<float> Jittered(float total, int seed)
    {
        var random = new Random(seed);
        var left = total;
        while (left > 1e-6f)
        {
            var dt = Math.Min(left, 0.004f + (float)random.NextDouble() * 0.04f);
            left -= dt;
            yield return dt;
        }
    }

    // ---------------------------------------------------------------- root motion

    [Fact]
    public void Root_motion_comes_out_of_a_looping_clip_at_any_frame_rate()
    {
        foreach (var frames in new[] { Frames(1f / 60, 150), Frames(1f / 24, 60), Jittered(2.5f, 7) })
        {
            var animator = new Animator(_clips, "Walk");
            var instance = Character(out var entity, new RootMotion { Bone = "Root" }, animator);
            var motion = Play(instance, entity, ref animator, frames);
            Close(new Vector3(0, 0, 2.5f), motion.PendingPosition, 2e-3f); // 2.5 passes of 1 m, across two loop wraps
            Close(new Vector3(0, 1, 0), instance.Pose[1].Translation, 1e-3f); // the hips stay over the spot too
            Assert.True(_animators.TryGetRootMotion(entity, out var last, out _));
            Assert.True(last.Z > 0);
        }
    }

    [Fact]
    public void Turning_comes_out_as_yaw_and_the_pose_keeps_its_heading()
    {
        var instance = Character(out var entity, new RootMotion { Bone = "Root" });
        var animator = new Animator(_clips, "Turn") { Loop = false };
        var motion = Play(instance, entity, ref animator, Frames(1f / 60, 30));
        Assert.Equal(MathF.PI / 4, motion.PendingYaw, 3);
        Close(Vector3.Zero, motion.PendingPosition);
        Assert.True(Quaternion.Dot(Quaternion.Identity, instance.Pose[0].Rotation) > 0.9999f);
        Close(new Vector3(0, 2, 0), instance.Pose[3].Translation); // the head isn't swung around

        // Without yaw extraction the pose turns and nothing accumulates.
        var keep = Character(out var other, new RootMotion { Bone = "Root", ExtractYaw = false });
        var animator2 = new Animator(_clips, "Turn") { Loop = false };
        foreach (var dt in Frames(1f / 60, 30))
        {
            _animators.BeginFrame(dt);
            _animators.PoseInstance(keep, other, ref animator2, dt);
        }
        Assert.Equal(0f, other.Get<RootMotion>().PendingYaw);
        Assert.True(Quaternion.Dot(Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4), keep.Pose[0].Rotation) > 0.9999f);
    }

    [Fact]
    public void A_crossfade_blends_the_motion_with_the_pose_weights()
    {
        var instance = Character(out var entity, new RootMotion { Bone = "Root" });
        var animator = new Animator(_clips, "Walk") { CrossFade = 0.5f };
        Play(instance, entity, ref animator, Frames(1f / 60, 30));
        entity.Get<RootMotion>().Consume(out _, out _);
        animator.Clip = "Run";
        var motion = Play(instance, entity, ref animator, Frames(1f / 60, 60));
        var expected = 0f;
        for (var i = 0; i < 60; i++)
        {
            var w = Math.Min((i + 1) / 30f, 1f); // the new clip's weight after this frame's fade step
            expected += ((1 - w) * 1f + w * 3f) / 60f;
        }
        Assert.Equal(expected, motion.PendingPosition.Z, 3);
    }

    [Fact]
    public void Graph_states_and_blend_trees_extract_blended_root_motion()
    {
        var graph = new AnimationGraph
        {
            Layers =
            [
                new AnimationLayer
                {
                    Name = "Base", Entry = "Move",
                    States = [new AnimationState { Name = "Move", Tree = "Speed", RootMotion = true }, new AnimationState { Name = "Still", Clip = "Walk" }],
                    Transitions = [new AnimationTransition { From = "Move", To = "Still", Duration = 0.5f, Conditions = [new AnimationCondition("stop", AnimationConditionOp.True)] }],
                },
            ],
            BlendTrees =
            [
                new AnimationBlendTree
                {
                    Name = "Speed", Kind = AnimationBlendTreeKind.Simple1D, ParameterX = "speed",
                    Children = [new AnimationBlendChild { Clip = "Walk", Threshold = 1 }, new AnimationBlendChild { Clip = "Run", Threshold = 3 }],
                },
            ],
        };
        var instance = Character(out var entity);
        instance.Setup = new PoseSetup();
        _animators.SetRoot(instance, instance.Setup, "Root");
        var parameters = new AnimationParameters();
        parameters.SetFloat("speed", 2f); // half walk, half run: 2 m/s
        _assets.TryGet<AnimationClipsAsset>(_clips.Id, out var clips);
        var total = Vector3.Zero;
        for (var i = 0; i < 90; i++)
        {
            var state = _animators.StepGraph(instance, entity, 1, graph, _clips.Id, clips!, parameters, 1f / 60);
            _animators.PoseGraph(instance, state, parameters);
            Assert.True(instance.Setup.HasDelta);
            total += instance.Setup.Delta.Position;
            Close(Vector3.Zero, instance.Pose[0].Translation);
        }
        Close(new Vector3(0, 0, 3f), total, 2e-3f); // 1.5 s at 2 m/s

        // Into a state without root motion: its share fades out with the transition, then nothing.
        parameters.SetTrigger("stop");
        total = Vector3.Zero;
        var expected = 0f;
        for (var i = 0; i < 60; i++)
        {
            var state = _animators.StepGraph(instance, entity, 1, graph, _clips.Id, clips!, parameters, 1f / 60);
            _animators.PoseGraph(instance, state, parameters);
            total += instance.Setup.Delta.Position;
            if (i < 30) expected += (1 - i / 30f) * 2f / 60f; // the state left fades out over the transition
        }
        Assert.Equal(expected, total.Z, 2);
    }

    [Fact]
    public void Root_motion_moves_the_transform_once_per_fixed_step_in_the_entitys_frame()
    {
        _app.AddSystem(Phase.FixedUpdate, new RootMotionTransformSystem(), SystemOrder.BeforePhysics);
        _app.Startup();
        var entity = _app.World.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), new Vector3(2)),
            new RootMotion { Mode = RootMotionMode.Transform });
        ref var motion = ref entity.Get<RootMotion>();
        motion.Accumulate(new Vector3(0, 0, 1), MathF.PI / 2); // forward 1, then turn left
        motion.Accumulate(new Vector3(0, 0, 1), 0f); // then forward 1 in the turned frame: +X
        Close(new Vector3(1, 0, 1), entity.Get<RootMotion>().PendingPosition);
        _app.Update(1.0 / 60);
        var t = entity.Get<Transform3D>();
        // The entity faces +X (90° about Y): local (1, 0, 1) × scale 2 turns into world (2, 0, -2).
        Close(new Vector3(2, 0, -2), t.Position);
        Assert.True(MathF.Abs(Quaternion.Dot(Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), t.Rotation)) > 0.9999f);
        Assert.Equal(Vector3.Zero, entity.Get<RootMotion>().PendingPosition);

        // Expose mode leaves the motion for game code.
        var exposed = _app.World.CreateEntity(new Transform3D(Vector3.Zero), new RootMotion());
        exposed.Get<RootMotion>().Accumulate(Vector3.UnitZ, 0f);
        _app.Update(1.0 / 60);
        Assert.Equal(Vector3.Zero, exposed.Get<Transform3D>().Position);
        Assert.True(exposed.Get<RootMotion>().Consume(out var p, out _));
        Assert.Equal(Vector3.UnitZ, p);
    }

    // ---------------------------------------------------------------- retargeting

    // Rig A: T-pose, hips at 1, a 1 m arm (two 0.5 m bones) straight out along +X, identity bone rotations.
    private static readonly string[] NamesA = ["Hips", "Spine", "Head", "UpperArm.L", "LowerArm.L", "Hand.L"];
    private static readonly int[] ParentsA = [-1, 0, 1, 1, 3, 4];
    private static readonly Vector3[] PositionsA = [new(0, 1, 0), new(0, 1.5f, 0), new(0, 2, 0), new(0.2f, 1.5f, 0), new(0.7f, 1.5f, 0), new(1.2f, 1.5f, 0)];

    // Rig B: other names, an extra root and collarbone, hips at 2, a 2 m arm in an A-pose (45° down), and bones whose
    // local axes are turned every which way.
    private static readonly string[] NamesB = ["Root", "pelvis", "spine_01", "head", "clavicle_l", "upperarm_l", "lowerarm_l", "hand_l"];
    private static readonly int[] ParentsB = [-1, 0, 1, 2, 2, 4, 5, 6];
    private static readonly Vector3 Down45 = Vector3.Normalize(new Vector3(1, -1, 0));
    private static readonly Vector3[] PositionsB =
    [
        Vector3.Zero, new(0, 2, 0), new(0, 3, 0), new(0, 4, 0), new(0.2f, 3, 0), new(0.4f, 3, 0),
        new Vector3(0.4f, 3, 0) + Down45, new Vector3(0.4f, 3, 0) + Down45 * 2,
    ];

    private static BonePose[] BindA() => PositionsA.Select(p => new BonePose(p, Quaternion.Identity, Vector3.One)).ToArray();

    private static BonePose[] BindB() => PositionsB.Select((p, i) =>
        new BonePose(p, Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.3f * i, -0.5f + 0.2f * i, 0.7f * i)), Vector3.One)).ToArray();

    private static readonly HumanoidRig RigA = HumanoidRig.Create(
        (HumanoidBone.Hips, "Hips"), (HumanoidBone.Spine, "Spine"), (HumanoidBone.Head, "Head"),
        (HumanoidBone.LeftUpperArm, "UpperArm.L"), (HumanoidBone.LeftLowerArm, "LowerArm.L"), (HumanoidBone.LeftHand, "Hand.L"));

    private static readonly HumanoidRig RigB = HumanoidRig.Create(
        (HumanoidBone.Hips, "pelvis"), (HumanoidBone.Spine, "spine_01"), (HumanoidBone.Head, "head"),
        (HumanoidBone.LeftUpperArm, "upperarm_l"), (HumanoidBone.LeftLowerArm, "lowerarm_l"), (HumanoidBone.LeftHand, "hand_l"));

    /// <summary>Rig A posed: hips moved and turned, the arm raised 45° and the forearm swung 60° forward.</summary>
    private static BonePose[] PoseA(Vector3 hips)
    {
        var local = new BonePose[NamesA.Length];
        PoseMath.ToLocal(BindA(), ParentsA, local);
        local[0] = new BonePose(hips, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 6), Vector3.One);
        local[1].Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.2f);
        local[3].Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4);
        local[4].Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 3);
        var model = new BonePose[NamesA.Length];
        PoseMath.ToModel(local, ParentsA, model);
        return model;
    }

    private static Vector3 Direction(BonePose[] pose, int from, int to) => Vector3.Normalize(pose[to].Translation - pose[from].Translation);

    [Fact]
    public void Retargeting_matches_bone_directions_and_the_end_effector_on_a_differently_built_rig()
    {
        var plan = RetargetPlan.Build(NamesA, BindA(), RigA, NamesB, ParentsB, BindB(), RigB);
        Assert.Empty(plan.Problems);
        Assert.Equal(2f, plan.HipScale);
        var source = PoseA(new Vector3(0.3f, 0.9f, 0.5f));
        var target = new BonePose[NamesB.Length];
        plan.Apply(source, target);

        // Every mapped segment points the same way (B's A-pose was turned onto A's T-pose first).
        Close(Direction(source, 0, 1), Direction(target, 1, 2));
        Close(Direction(source, 1, 2), Direction(target, 2, 3));
        Close(Direction(source, 3, 4), Direction(target, 5, 6));
        Close(Direction(source, 4, 5), Direction(target, 6, 7));
        // The hand, relative to the shoulder and in arm lengths, lands in the same place.
        Close((source[5].Translation - source[3].Translation) / 1f, (target[7].Translation - target[5].Translation) / 2f);
        // The hips travel scaled by hip height; bone lengths stay the target's.
        Close(new Vector3(0.6f, 1.8f, 1f), target[1].Translation);
        Assert.Equal(1f, Vector3.Distance(target[5].Translation, target[6].Translation), 4);
        Assert.Equal(0f, Vector3.Distance(target[0].Translation, Vector3.Zero), 4); // unmapped root: bind pose

        // In the rest pose, B's arm is lifted into A's T-pose.
        plan.Apply(BindA(), target);
        Close(Vector3.UnitX, Direction(target, 5, 6));
    }

    [Fact]
    public void A_graph_plays_rig_a_clips_on_rig_b_with_root_motion_through_the_hips()
    {
        var plan = RetargetPlan.Build(NamesA, BindA(), RigA, NamesB, ParentsB, BindB(), RigB);
        var clips = new AnimationClipsAsset
        {
            Count = 1, Names = ["Walk"], Durations = [1f], BoneCounts = [NamesA.Length], FileEvents = [[]],
            Managed = [Clip(t => PoseA(new Vector3(0, 1, t)))],
        };
        var entity = _app.World.CreateEntity(new Transform3D(Vector3.Zero));
        var instance = new SkinInstance
        {
            Owner = entity, BoneNames = NamesB, Parents = ParentsB, Bind = BindB(), Pose = BindB(), Scratch = new BonePose[NamesB.Length],
            Setup = new PoseSetup { Retarget = plan },
        };
        _animators.SetRoot(instance, instance.Setup!, "pelvis");
        var graph = new AnimationGraph
        {
            Layers = [new AnimationLayer { Name = "Base", States = [new AnimationState { Name = "Walk", Clip = "Walk", RootMotion = true }] }],
        };
        var parameters = new AnimationParameters();
        var travel = Vector3.Zero;
        for (var i = 0; i < 30; i++)
        {
            var state = _animators.StepGraph(instance, entity, 2, graph, 99, clips, parameters, 1f / 60);
            _animators.PoseGraph(instance, state, parameters);
            travel += instance.Setup!.Delta.Position;
        }
        Close(new Vector3(0, 0, 1f), travel); // 0.5 s at 1 m/s on rig A, twice the hip height on rig B
        var expected = new BonePose[NamesB.Length];
        plan.Apply(PoseA(new Vector3(0, 1, 0)), expected); // stripped back to the clip's starting spot
        for (var b = 0; b < NamesB.Length; b++) Close(expected[b].Translation, instance.Pose[b].Translation, 2e-3f);
    }

    // ---------------------------------------------------------------- hit reactions

    [Fact]
    public void A_one_shot_additive_flinch_rises_holds_and_falls_with_its_envelope()
    {
        var clips = new AnimationClipsAsset
        {
            Count = 2, Names = ["Idle", "Flinch"], Durations = [1f, 0.5f], BoneCounts = [4, 4], FileEvents = [[], []],
            // The head jerks back along Z, relative to the clip's first keyframe.
            Managed = [Clip(_ => BindPose()), Clip(t => BindPose().Select((b, i) => i == 3 ? b with { Translation = b.Translation + new Vector3(0, 0, -2 * t) } : b).ToArray(), 0.5f)],
        };
        var graph = new AnimationGraph
        {
            Layers =
            [
                new AnimationLayer { Name = "Base", States = [new AnimationState { Name = "Idle", Clip = "Idle" }] },
                new AnimationLayer
                {
                    Name = "Hit", Blend = AnimationLayerBlend.Additive, Entry = "None",
                    States = [new AnimationState { Name = "None" }, new AnimationState { Name = "Flinch", Clip = "Flinch", Loop = false }],
                },
            ],
        };
        var entity = _app.World.CreateEntity(new Transform3D(Vector3.Zero));
        var instance = new SkinInstance { Owner = entity, BoneNames = Bones, Parents = Parents, Bind = BindPose(), Pose = BindPose(), Scratch = new BonePose[4] };
        var parameters = new AnimationParameters();
        GraphState Step()
        {
            var s = _animators.StepGraph(instance, entity, 3, graph, 98, clips, parameters, 1f / 60);
            _animators.PoseGraph(instance, s, parameters);
            return s;
        }
        var state = Step();
        Assert.Equal(0f, instance.Pose[3].Translation.Z, 4); // the empty entry state adds nothing

        GraphRunner.PlayOneShot(state, 1, 1, fadeIn: 0.1f, fadeOut: 0.1f);
        var weights = new List<float>();
        var heads = new List<float>();
        for (var i = 0; i < 40; i++)
        {
            Step();
            weights.Add(Animators.LayerState(state, 1).Weight);
            heads.Add(instance.Pose[3].Translation.Z);
        }
        Assert.Equal(0.5f, weights[2], 2); // 3/60 s into a 0.1 s rise
        Assert.Equal(1f, weights[14], 3); // held
        Assert.Equal(-0.5f, heads[14], 2); // 0.25 s in: -0.5 at full weight
        Assert.Equal(0.5f, weights[26], 1); // 0.05 s before the end of the pass
        Assert.Equal(0f, weights[35]); // done
        Assert.Equal(0f, heads[35], 4);
    }

    // ---------------------------------------------------------------- body drives

    [Fact]
    public void Driven_bones_follow_their_bodies_and_fade_back_to_the_animation()
    {
        var poses = new SkeletonPoses { Source = _animators };
        _animators.Poses = poses;
        var instance = Character(out var character, new Animator(_clips, "Idle"));
        var animator = character.Get<Animator>();
        Frame();

        var skeleton = _animators.GetSkeleton(character)!;
        Assert.Equal(Bones, skeleton.Names.ToArray());
        Assert.Equal(2, skeleton.Find("spine"));
        var world = new Matrix4x4[4];
        Assert.True(_animators.TryGetBoneWorldMatrices(character, world));
        Close(new Vector3(0, 1.5f, 0), world[2].Translation);

        // A body where the spine is, then moved 2 m along X and tipped 90° about X.
        var start = world[2];
        var body = _app.World.CreateEntity(new Transform3D(Vector3.Zero), new RenderMatrix { Value = start });
        Matrix4x4.Invert(start, out var inverse);
        poses.Drive(character, [new BoneDrive { Bone = 2, Body = body, Offset = start * inverse }]);
        var moved = Matrix4x4.CreateRotationX(MathF.PI / 2) * Matrix4x4.CreateTranslation(2, 1.5f, 0);
        body.Get<RenderMatrix>().Value = moved;
        Frame();
        Close(new Vector3(2, 1.5f, 0), instance.Pose[2].Translation);
        Close(new Vector3(2, 1.5f, 0.5f), instance.Pose[3].Translation); // the head rides on the spine: up turned to +Z
        Close(new Vector3(0, 1, 0), instance.Pose[1].Translation); // undriven parents keep the animation

        // Released: the body may go at once; the pose fades back from where it was.
        body.Delete();
        poses.Release(character, blendOut: 0.5f);
        Frame();
        Assert.True(instance.Pose[2].Translation.X is > 1.8f and < 2f);
        for (var i = 0; i < 40; i++) Frame();
        Assert.False(poses.IsDriven(character));
        Close(new Vector3(0, 1.5f, 0), instance.Pose[2].Translation);

        void Frame()
        {
            _animators.BeginFrame(1f / 60);
            _animators.PoseInstance(instance, character, ref animator, 1f / 60);
            _animators.Finish();
        }
    }

    // ---------------------------------------------------------------- hitbox windows

    private sealed class AnimateSystem(Animators animators, SkinInstance instance, Entity entity) : GameSystem
    {
        protected override void OnUpdate()
        {
            animators.BeginFrame(Delta);
            animators.BeginEvents();
            animators.PoseInstance(instance, entity, ref entity.Get<Animator>(), Delta);
            animators.RaiseEvents();
        }
    }

    [Fact]
    public void Animation_events_open_hitbox_windows_on_the_same_ticks_as_the_servers_timing_data()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new CombatPlugin());
        _animators.AddEvent(_clips, "Punch", "hitbox_on:fist", 0.255f);
        _animators.AddEvent(_clips, "Punch", "hitbox_off:fist", 0.505f, normalized: true);
        var instance = Character(out var fighter, new Animator(_clips, "Punch") { Loop = false });
        var character = app.World.CreateEntity(new Transform3D(Vector3.Zero), fighter.Get<Animator>());
        instance.Owner = character;
        _animators.Track(instance);
        var fist = app.World.CreateEntity(new Transform3D(Vector3.Zero), new Hitbox(CombatShape.Sphere(0.2f), character, "fist"));
        app.AddSystem(Phase.Update, new AnimateSystem(_animators, instance, character), SystemOrder.Late);
        app.AddSystem(Phase.Update, new AnimationHitboxSystem(_animators, app.Resources), SystemOrder.Late + 5);
        app.Startup();

        // The server: the same events from timing data, a playhead per fixed step, a hitbox of its own.
        var timing = new AnimationTiming();
        var punch = timing.AddClip("Punch", 1f);
        timing.AddEvent("Punch", "hitbox_on:fist", 0.255f);
        timing.AddEvent("Punch", "hitbox_off:fist", 0.505f, normalized: true);
        var serverOwner = app.World.CreateEntity(new Transform3D(Vector3.Zero));
        var serverFist = app.World.CreateEntity(new Transform3D(Vector3.Zero), new Hitbox(CombatShape.Sphere(0.2f), serverOwner, "fist"));
        var hitboxes = app.Resources.Get<Hitboxes>();
        var playhead = new ClipPlayhead(punch);
        var crossed = new List<int>();

        var client = new List<bool>();
        var server = new List<bool>();
        for (var frame = 0; frame < 50; frame++)
        {
            app.Update(1.0 / 60);
            client.Add(fist.Get<Hitbox>().Active);
            crossed.Clear();
            playhead.Advance(timing, 1f / 60, crossed);
            foreach (var e in crossed) hitboxes.HandleAnimationEvent(serverOwner, timing.EventName(punch, e));
            server.Add(serverFist.Get<Hitbox>().Active);
        }
        Assert.Equal(server, client);
        Assert.Equal(15, client.IndexOf(true));
        Assert.Equal(30, client.LastIndexOf(true) + 1);
    }

    // ---------------------------------------------------------------- timing data vs the client's loader

    [Fact]
    public unsafe void Timing_data_reads_the_same_clip_names_and_lengths_as_the_client_loader()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "m18-fixtures", "robot.glb");
        var timing = AnimationTiming.Read(File.ReadAllBytes(path), File.ReadAllBytes(Path.ChangeExtension(path, null) + ".anim.data.json"));
        var count = 0;
        var native = Raylib_cs.Raylib.LoadModelAnimations(path, ref count);
        try
        {
            Assert.Equal(count, timing.ClipCount);
            for (var i = 0; i < count; i++)
            {
                Assert.Equal(native[i].NameToString(), timing.ClipName(i));
                Assert.Equal(Math.Max(native[i].KeyFrameCount - 1, 0) / AnimationClipsAsset.FramesPerSecond, timing.Duration(i));
            }
        }
        finally
        {
            Raylib_cs.Raylib.UnloadModelAnimations(native, count);
        }
        var walk = timing.FindClip("Robot_Walking");
        Assert.Equal(2, timing.EventTimes(walk).Length); // the sidecar's footsteps
        Assert.Equal(timing.Duration(walk) * 0.5f, timing.EventTimes(walk)[1]);
    }
}
