using System.Numerics;
using System.Text;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>
/// M17 animation graphs and IK: state machine transitions (conditions, exit time, triggers, any state, interruption),
/// blend tree weights and synced time, layers with masks, additive layers and mirroring, events from weighted clips,
/// the graph asset (round trip and hot reload), the IK solvers, and zero allocations once warm. No GPU: clips are
/// managed keyframes on a five-bone skeleton.
/// </summary>
public sealed class AnimationGraphTests
{
    // ---------------------------------------------------------------- rig

    // Root(0) -> Spine(1) -> Head(2), Arm.L(3), Arm.R(4). Every clip moves the whole rig by (Id, seconds, 0), so the
    // root's X says which clip is playing and its Y how far into it.
    private static readonly string[] Bones = ["Root", "Spine", "Head", "Arm.L", "Arm.R"];
    private static readonly int[] Parents = [-1, 0, 1, 1, 1];
    private static readonly Vector3[] BindPositions = [Vector3.Zero, new(0, 1, 0), new(0, 2, 0), new(1, 1.5f, 0), new(-1, 1.5f, 0)];

    private static BonePose[] BindPose() => BindPositions.Select(p => new BonePose(p, Quaternion.Identity, Vector3.One)).ToArray();

    private static readonly Quaternion Wave = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);

    /// <summary>A clip as keyframes at 60/s: <paramref name="pose"/> gives the model-space pose at a time.</summary>
    private static BonePose[][] Clip(float duration, Func<float, BonePose[]> pose)
    {
        var frames = (int)MathF.Round(duration * AnimationClipsAsset.FramesPerSecond) + 1;
        return Enumerable.Range(0, frames).Select(f => pose(f / AnimationClipsAsset.FramesPerSecond)).ToArray();
    }

    private static BonePose[] Moved(float id, float t) =>
        BindPose().Select(b => b with { Translation = b.Translation + new Vector3(id, t, 0) }).ToArray();

    private sealed class Rig
    {
        public readonly App App = new(new AppConfig { DefaultPlugins = DefaultPlugins.None });
        public readonly Animators Animators;
        public readonly AnimationClipsAsset Clips;
        public readonly SkinInstance Instance;
        public readonly Entity Entity;
        public AnimationParameters Params;
        public AnimationGraph Graph;
        public GraphState? State;

        public Rig(AnimationGraph graph, ClipEventDef[][]? events = null)
        {
            var assets = new AssetServer(new AssetConfig { Root = Path.GetTempPath(), HotReload = false });
            Animators = new Animators(new Models(new Window("t", 8, 8), assets));
            string[] names = ["Idle", "Walk", "Run", "Jump", "Wave", "Nod"];
            BonePose[][][] frames =
            [
                Clip(1f, t => Moved(0, t)),
                Clip(1f, t => Moved(1, t)),
                Clip(0.5f, t => Moved(2, t)),
                Clip(1f, t => Moved(3, t)),
                Clip(1f, _ => BindPose().Select((b, i) => i == 3 ? b with { Rotation = Wave } : b).ToArray()),
                Clip(1f, t => BindPose().Select((b, i) => i == 2 ? b with { Translation = b.Translation + new Vector3(0, 0, t) } : b).ToArray()),
            ];
            Clips = new AnimationClipsAsset
            {
                Count = names.Length, Names = names, Managed = frames,
                Durations = frames.Select(f => (f.Length - 1) / AnimationClipsAsset.FramesPerSecond).ToArray(),
                BoneCounts = frames.Select(_ => Bones.Length).ToArray(),
                FileEvents = events ?? names.Select(_ => Array.Empty<ClipEventDef>()).ToArray(),
            };
            Entity = App.World.CreateEntity();
            Instance = new SkinInstance
            {
                Owner = Entity, BoneNames = Bones, Parents = Parents, Bind = BindPose(), Pose = BindPose(), Scratch = new BonePose[Bones.Length],
            };
            Graph = graph;
        }

        /// <summary>One frame; returns the event names fired.</summary>
        public string[] Step(float dt)
        {
            Animators.BeginEvents();
            State = Animators.StepGraph(Instance, Entity, 1, Graph, 7, Clips, Params, dt);
            Animators.PoseGraph(Instance, State, Params);
            return Animators.Events.ToArray().Select(e => e.Name).ToArray();
        }

        /// <summary>One frame without collecting the event names (which allocates).</summary>
        public void StepQuiet(float dt)
        {
            Animators.BeginEvents();
            State = Animators.StepGraph(Instance, Entity, 1, Graph, 7, Clips, Params, dt);
            Animators.PoseGraph(Instance, State, Params);
        }

        public AnimationLayerState Layer(int layer = 0) => Animators.LayerState(State!, layer);
        public string? Current => Layer().State;
        public Vector3 Root => Instance.Pose[0].Translation;
    }

    private static AnimationState S(string name, string? clip = null, string? tree = null, bool loop = true, bool mirror = false) =>
        new() { Name = name, Clip = clip, Tree = tree, Loop = loop, Mirror = mirror };

    private static AnimationTransition T(string from, string to, float duration = 0f, float? exit = null,
        AnimationInterruption interruption = AnimationInterruption.None, bool toSelf = false, params AnimationCondition[] conditions) =>
        new() { From = from, To = to, Duration = duration, ExitTime = exit, Interruption = interruption, CanTransitionToSelf = toSelf, Conditions = conditions };

    private static AnimationGraph Locomotion(params AnimationTransition[] extra) => new()
    {
        Layers =
        [
            new AnimationLayer
            {
                Name = "Base", Entry = "Idle",
                States = [S("Idle", "Idle"), S("Walk", "Walk"), S("Run", "Run"), S("Jump", "Jump", loop: false), S("Move", tree: "Move")],
                Transitions =
                [
                    T("*", "Jump", conditions: new AnimationCondition("jump", AnimationConditionOp.True)),
                    T("Jump", "Idle", exit: 1f),
                    T("Idle", "Walk", 0.2f, conditions: new AnimationCondition("speed", AnimationConditionOp.Greater, 0.5f)),
                    T("Walk", "Idle", 0.2f, conditions: new AnimationCondition("speed", AnimationConditionOp.Less, 0.5f)),
                    .. extra,
                ],
            },
        ],
        BlendTrees =
        [
            new AnimationBlendTree
            {
                Name = "Move", Kind = AnimationBlendTreeKind.Simple1D, ParameterX = "speed",
                Children = [new AnimationBlendChild { Clip = "Walk", Threshold = 1 }, new AnimationBlendChild { Clip = "Run", Threshold = 2 }],
            },
        ],
    };

    private static void Close(float expected, float actual, float tolerance = 1e-3f) => Assert.InRange(actual, expected - tolerance, expected + tolerance);

    private static void Close(Vector3 expected, Vector3 actual, float tolerance = 1e-3f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    // ---------------------------------------------------------------- state machine

    [Fact]
    public void A_condition_starts_a_crossfade_that_blends_and_finishes()
    {
        var rig = new Rig(Locomotion());
        rig.Step(0.1f);
        Assert.Equal("Idle", rig.Current);
        Close(0f, rig.Root.X);

        rig.Params.SetFloat("speed", 1f);
        rig.Step(0.1f); // the transition starts this frame
        Assert.Equal("Walk", rig.Layer().NextState);
        rig.Step(0.1f);
        Close(0.5f, rig.Layer().TransitionProgress);
        Close(0.5f, rig.Root.X); // halfway from Idle (x = 0) to Walk (x = 1)
        rig.Step(0.1f);
        Assert.Equal("Walk", rig.Current);
        Assert.False(rig.Layer().InTransition);
        Close(1f, rig.Root.X);
    }

    [Fact]
    public void Exit_time_waits_for_the_state_and_reopens_once_per_loop()
    {
        // A one-shot state leaves when it reaches its exit time.
        var rig = new Rig(Locomotion());
        rig.Step(0.1f);
        rig.Params.SetTrigger("jump");
        rig.Step(0.1f);
        Assert.Equal("Jump", rig.Current);
        for (var i = 0; i < 8; i++) rig.Step(0.1f);
        Assert.Equal("Jump", rig.Current); // 0.8 of the way
        rig.Step(0.1f);
        rig.Step(0.1f);
        Assert.Equal("Idle", rig.Current);

        // A looping state with an exit time below 1 opens as its time crosses it.
        Assert.False(GraphRunner.ExitReached(0.2, 0.4, 0.5f, loop: true));
        Assert.True(GraphRunner.ExitReached(0.4, 0.6, 0.5f, loop: true));
        Assert.False(GraphRunner.ExitReached(0.6, 0.8, 0.5f, loop: true)); // closed again until the next pass
        Assert.True(GraphRunner.ExitReached(1.4, 1.6, 0.5f, loop: true));
        Assert.True(GraphRunner.ExitReached(0.0, 0.1, 0f, loop: true)); // half-open: the start counts
        Assert.True(GraphRunner.ExitReached(2.0, 2.1, 1.5f, loop: true)); // 1 and over: open once reached, and stays open
        Assert.False(GraphRunner.ExitReached(0.2, 0.4, 0.5f, loop: false));
        Assert.True(GraphRunner.ExitReached(0.6, 0.6, 0.5f, loop: false));

        var loop = new Rig(Locomotion(T("Idle", "Run", exit: 0.5f)));
        loop.Step(0.2f);
        loop.Step(0.2f);
        Assert.Equal("Idle", loop.Current);
        loop.Step(0.2f); // 0.4 -> 0.6 crosses 0.5
        Assert.Equal("Run", loop.Current);
    }

    [Fact]
    public void A_trigger_fires_one_transition_per_set_and_is_never_written_back()
    {
        var rig = new Rig(Locomotion());
        rig.Step(0.1f);
        rig.Params.SetTrigger("jump");
        var before = rig.Params;
        rig.Step(0.1f);
        Assert.Equal("Jump", rig.Current);
        Assert.Equal(before.P0.Int, rig.Params.P0.Int); // the graph only reads the parameters
        for (var i = 0; i < 12; i++) rig.Step(0.1f);
        Assert.Equal("Idle", rig.Current); // consumed: it doesn't fire again
        rig.Params.SetTrigger("jump");
        rig.Params.SetTrigger("jump"); // twice before the graph saw it: fires once
        rig.Step(0.1f);
        Assert.Equal("Jump", rig.Current);
        for (var i = 0; i < 12; i++) rig.Step(0.1f);
        Assert.Equal("Idle", rig.Current);

        rig.Params.SetTrigger("jump");
        rig.Params.ResetTrigger("jump"); // cancelled before it was consumed
        rig.Step(0.1f);
        Assert.Equal("Idle", rig.Current);
    }

    [Fact]
    public void Triggers_set_before_the_graph_started_count_as_consumed()
    {
        // A late-joining client receives a parameter component whose trigger was set long ago.
        var rig = new Rig(Locomotion());
        rig.Params.SetTrigger("jump");
        rig.Params.SetTrigger("jump");
        rig.Step(0.1f);
        rig.Step(0.1f);
        Assert.Equal("Idle", rig.Current);
        rig.Params.SetTrigger("jump");
        rig.Step(0.1f);
        Assert.Equal("Jump", rig.Current);

        // A trigger that first appears after the graph started fires.
        var fresh = new Rig(Locomotion());
        fresh.Step(0.1f);
        fresh.Params.SetTrigger("jump");
        fresh.Step(0.1f);
        Assert.Equal("Jump", fresh.Current);
    }

    [Fact]
    public void Any_state_transitions_dont_restart_their_target_unless_allowed()
    {
        var hit = new AnimationCondition("hit", AnimationConditionOp.True);
        var rig = new Rig(Locomotion(T("*", "Run", conditions: hit)));
        rig.Params.SetBool("hit", true);
        rig.Step(0.1f);
        Assert.Equal("Run", rig.Current);
        rig.Step(0.1f);
        rig.Step(0.1f);
        Assert.True(rig.Layer().NormalizedTime > 0.3f); // kept playing

        var again = new Rig(Locomotion(T("*", "Run", toSelf: true, conditions: hit)));
        again.Params.SetBool("hit", true);
        again.Step(0.1f);
        again.Step(0.1f);
        again.Step(0.1f);
        Assert.Equal("Run", again.Current);
        Assert.Equal(0f, again.Layer().NormalizedTime); // restarted every frame
    }

    [Fact]
    public void Interruption_rules_decide_which_transitions_cut_into_a_running_one()
    {
        AnimationGraph Graph(AnimationInterruption rule) => Locomotion(
            T("Idle", "Walk", 1f, interruption: rule, conditions: new AnimationCondition("go", AnimationConditionOp.True)),
            T("Walk", "Run", 0.5f, conditions: new AnimationCondition("fast", AnimationConditionOp.True)));

        var none = new Rig(Graph(AnimationInterruption.None));
        none.Params.SetBool("go", true);
        none.Step(0.1f);
        none.Step(0.25f);
        none.Params.SetBool("fast", true);
        none.Step(0.25f);
        Assert.Equal(("Idle", "Walk"), (none.Layer().State, none.Layer().NextState)); // not interrupted

        var next = new Rig(Graph(AnimationInterruption.Next));
        next.Params.SetBool("go", true);
        next.Step(0.1f);
        next.Step(0.25f);
        var halfway = next.Root.X;
        next.Params.SetBool("fast", true);
        next.Step(0.1f);
        var layer = next.Layer();
        Assert.Null(layer.State); // fading out from the frozen pose it had reached
        Assert.Equal("Run", layer.NextState);
        Close(halfway, next.Root.X, 0.02f); // no pop: starts from that pose
        for (var i = 0; i < 6; i++) next.Step(0.1f);
        Assert.Equal("Run", next.Current);
        Close(2f, next.Root.X);
    }

    [Fact]
    public void Missing_parameters_fail_conditions_and_problems_are_reported_not_thrown()
    {
        var rig = new Rig(Locomotion());
        for (var i = 0; i < 5; i++) rig.Step(0.1f);
        Assert.Equal("Idle", rig.Current); // no "speed" at all

        var broken = new AnimationGraph
        {
            Layers = [new AnimationLayer { Entry = "Nope", States = [S("A", "NoSuchClip"), S("B", tree: "NoTree")], Transitions = [T("A", "Missing")] }],
            BlendTrees = [new AnimationBlendTree { Name = "Loop", Children = [new AnimationBlendChild { Tree = "Loop" }] }],
        };
        var plan = GraphPlan.Compile(broken, new Rig(broken).Clips);
        Assert.Contains(plan.Problems, p => p.Contains("NoSuchClip"));
        Assert.Contains(plan.Problems, p => p.Contains("NoTree"));
        Assert.Contains(plan.Problems, p => p.Contains("Missing"));
        Assert.Contains(plan.Problems, p => p.Contains("contains itself"));
        Assert.Contains(plan.Problems, p => p.Contains("Nope"));
        var bad = new Rig(broken);
        bad.Step(0.1f);
        Assert.Equal("A", bad.Current);
        Close(BindPositions[2], bad.Instance.Pose[2].Translation); // plays the bind pose
    }

    [Fact]
    public void Play_state_from_code_switches_or_crossfades_and_reports_state_and_time()
    {
        var rig = new Rig(Locomotion());
        rig.Step(0.1f);
        GraphRunner.Play(rig.State!, 0, rig.State!.Plan!.Layers[0].FindState("Run"), 0f, 0.5f);
        rig.Step(0.1f);
        var layer = rig.Layer();
        Assert.Equal("Run", layer.State);
        Close(0.7f, layer.NormalizedTime); // 0.5 + 0.1 s of a 0.5 s clip
        Assert.Equal("Base", layer.Layer);
        Assert.Equal(1f, layer.Weight);
    }

    // ---------------------------------------------------------------- blend trees

    [Fact]
    public void One_d_weights_are_exact_at_thresholds_linear_between_and_clamped_outside()
    {
        float[] thresholds = [0f, 2f, 6f];
        var w = new float[3];
        BlendTreeMath.Weights1D(thresholds, 2f, w);
        Assert.Equal([0f, 1f, 0f], w);
        BlendTreeMath.Weights1D(thresholds, 4f, w);
        Assert.Equal([0f, 0.5f, 0.5f], w);
        BlendTreeMath.Weights1D(thresholds, 0.5f, w);
        Assert.Equal([0.75f, 0.25f, 0f], w);
        BlendTreeMath.Weights1D(thresholds, -3f, w);
        Assert.Equal([1f, 0f, 0f], w);
        BlendTreeMath.Weights1D(thresholds, 99f, w);
        Assert.Equal([0f, 0f, 1f], w);
        BlendTreeMath.Weights1D([5f, 1f, 3f], 2f, w); // unsorted thresholds work too
        Assert.Equal([0f, 0.5f, 0.5f], w);
    }

    public static TheoryData<AnimationBlendTreeKind> TwoD => [AnimationBlendTreeKind.Cartesian2D, AnimationBlendTreeKind.Directional2D];

    [Theory]
    [MemberData(nameof(TwoD))]
    public void Two_d_weights_are_exact_at_children_and_sum_to_one_everywhere(AnimationBlendTreeKind kind)
    {
        // Idle at the centre, walks in four directions, runs further out.
        Vector2[] points = [Vector2.Zero, new(0, 1), new(1, 0), new(0, -1), new(-1, 0), new(0, 3), new(3, 0)];
        var w = new float[points.Length];
        void Weights(Vector2 p)
        {
            if (kind == AnimationBlendTreeKind.Cartesian2D) BlendTreeMath.WeightsCartesian(points, p, w);
            else BlendTreeMath.WeightsDirectional(points, p, w);
        }
        for (var i = 0; i < points.Length; i++)
        {
            Weights(points[i]);
            Close(1f, w[i], 1e-4f);
        }
        var random = new Random(3);
        for (var i = 0; i < 200; i++)
        {
            Weights(new Vector2(random.NextSingle() * 8 - 4, random.NextSingle() * 8 - 4));
            Close(1f, w.Sum(), 1e-4f);
            Assert.All(w, x => Assert.InRange(x, 0f, 1f));
        }
        // Halfway between forward and right on the walk circle: those two share it, nothing at the back.
        Weights(Vector2.Normalize(new Vector2(1, 1)));
        Assert.True(w[1] > 0.2f && w[2] > 0.2f && MathF.Abs(w[1] - w[2]) < 1e-4f);
        Assert.Equal(0f, w[3]);
        Assert.Equal(0f, w[4]);
    }

    [Fact]
    public void Directional_blending_keeps_speed_along_the_circle()
    {
        // Between two directions at equal speed, a directional tree gives no weight to the idle in the middle.
        Vector2[] points = [Vector2.Zero, new(0, 1), new(1, 0)];
        var w = new float[3];
        BlendTreeMath.WeightsDirectional(points, Vector2.Normalize(new Vector2(1, 1)), w);
        Assert.True(w[0] < 0.05f, $"idle got {w[0]}");
        BlendTreeMath.WeightsDirectional(points, new Vector2(0, 0.5f), w);
        Close(0.5f, w[0], 1e-3f); // half speed forward: half idle, half walk
        Close(0.5f, w[1], 1e-3f);
    }

    [Fact]
    public void Blended_clips_share_one_normalized_time_over_the_weighted_length()
    {
        var rig = new Rig(Locomotion());
        rig.Params.SetFloat("speed", 1.5f); // Walk (1 s) and Run (0.5 s) half each: 0.75 s long
        rig.Step(0f);
        GraphRunner.Play(rig.State!, 0, rig.State!.Plan!.Layers[0].FindState("Move"), 0f, 0f);
        rig.Step(0.375f);
        var layer = rig.Layer();
        Assert.Equal("Move", layer.State);
        Close(0.5f, layer.NormalizedTime);
        // Walk at 0.5 s and Run at 0.25 s, half each: x halfway between 1 and 2, y halfway between 0.5 and 0.25.
        Close(new Vector3(1.5f, 0.375f, 0f), rig.Root);
    }

    // ---------------------------------------------------------------- layers

    private static AnimationGraph Layered(AnimationLayer upper) => new()
    {
        Layers = [new AnimationLayer { Name = "Base", States = [S("Walk", "Walk")] }, upper],
    };

    [Fact]
    public void An_override_layer_masked_to_a_subtree_moves_only_those_bones_and_keeps_them_attached()
    {
        var rig = new Rig(Layered(new AnimationLayer { Name = "Upper", MaskRoots = ["Arm.L"], States = [S("Wave", "Wave")] }));
        rig.Step(0.5f);
        var pose = rig.Instance.Pose;
        var offset = new Vector3(1, 0.5f, 0); // Walk at 0.5 s
        Close(offset, pose[0].Translation); // the root walks
        Close(BindPositions[3] + offset, pose[3].Translation); // the arm stays on the walking body...
        Assert.True(Quaternion.Dot(Wave, pose[3].Rotation) > 0.9999f); // ...and waves
        Assert.True(Quaternion.Dot(Quaternion.Identity, pose[4].Rotation) > 0.9999f); // the other arm doesn't
        Close(BindPositions[2] + offset, pose[2].Translation);

        var half = new Rig(Layered(new AnimationLayer { Name = "Upper", Weight = 0.5f, MaskBones = ["arm.l"], States = [S("Wave", "Wave")] }));
        half.Step(0.5f);
        Close(MathF.PI / 4, 2 * MathF.Acos(Math.Clamp(half.Instance.Pose[3].Rotation.W, -1f, 1f))); // half the wave
        Assert.Equal(0.5f, half.Layer(1).Weight);

        var faded = new Rig(Layered(new AnimationLayer { Name = "Upper", WeightParameter = "aim", States = [S("Wave", "Wave")] }));
        faded.Step(0.5f);
        Assert.True(Quaternion.Dot(Quaternion.Identity, faded.Instance.Pose[3].Rotation) > 0.9999f); // "aim" is 0
        faded.Params.SetFloat("aim", 1f);
        faded.Step(0.1f);
        Assert.True(Quaternion.Dot(Wave, faded.Instance.Pose[3].Rotation) > 0.9999f);
    }

    [Fact]
    public void Layer_masks_resolve_bones_and_subtrees_by_name()
    {
        var mask = PoseMath.Mask(Bones, Parents, ["Head"], ["Arm.R"])!;
        Assert.Equal([0f, 0f, 1f, 0f, 1f], mask);
        Assert.Equal([0f, 1f, 1f, 1f, 1f], PoseMath.Mask(Bones, Parents, [], ["Spine"])!);
        Assert.Null(PoseMath.Mask(Bones, Parents, [], []));
        var unknown = new List<string>();
        PoseMath.Mask(Bones, Parents, ["Tail"], [], unknown.Add);
        Assert.Equal(["Tail"], unknown);
    }

    [Fact]
    public void An_additive_layer_adds_its_motion_since_its_first_frame()
    {
        var rig = new Rig(Layered(new AnimationLayer { Name = "Nod", Blend = AnimationLayerBlend.Additive, States = [S("Nod", "Nod")] }));
        rig.Step(0.5f);
        var offset = new Vector3(1, 0.5f, 0); // Walk at 0.5 s
        Close(BindPositions[2] + offset + new Vector3(0, 0, 0.5f), rig.Instance.Pose[2].Translation); // + Nod's 0.5 forward
        Close(BindPositions[3] + offset, rig.Instance.Pose[3].Translation); // the rest is the base pose
    }

    [Fact]
    public void Local_and_model_poses_convert_both_ways()
    {
        var model = BindPose();
        model[1] = new BonePose(new Vector3(0.2f, 1, 0.1f), Quaternion.CreateFromYawPitchRoll(0.3f, 0.1f, -0.2f), Vector3.One);
        model[2] = new BonePose(new Vector3(0.5f, 2, 0.3f), Quaternion.CreateFromYawPitchRoll(-0.4f, 0.2f, 0.1f), Vector3.One);
        var local = new BonePose[5];
        var back = new BonePose[5];
        PoseMath.ToLocal(model, Parents, local);
        PoseMath.ToModel(local, Parents, back);
        for (var i = 0; i < 5; i++)
        {
            Close(model[i].Translation, back[i].Translation, 1e-4f);
            Assert.True(MathF.Abs(Quaternion.Dot(model[i].Rotation, back[i].Rotation)) > 0.99999f);
        }
    }

    [Fact]
    public void Mirroring_swaps_left_and_right_and_reflects_the_motion()
    {
        Assert.Equal([0, 1, 2, 4, 3], PoseMath.MirrorPartners(Bones));
        Assert.Equal("hand_R", PoseMath.Counterpart("hand_L"));
        Assert.Equal("LeftFoot", PoseMath.Counterpart("RightFoot"));
        Assert.Equal("L_thigh", PoseMath.Counterpart("R_thigh"));
        Assert.Null(PoseMath.Counterpart("Spine"));

        var rig = new Rig(new AnimationGraph { Layers = [new AnimationLayer { States = [S("Wave", "Wave", mirror: true)] }] });
        rig.Step(0.1f);
        var pose = rig.Instance.Pose;
        var mirrored = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2);
        Assert.True(MathF.Abs(Quaternion.Dot(mirrored, pose[4].Rotation)) > 0.9999f); // the right arm waves the other way
        Close(BindPositions[4], pose[4].Translation); // in its own place
        Assert.True(MathF.Abs(Quaternion.Dot(Quaternion.Identity, pose[3].Rotation)) > 0.9999f); // the left arm is still
    }

    // ---------------------------------------------------------------- events

    [Fact]
    public void A_blend_tree_fires_only_its_heaviest_clip_and_a_transition_only_its_target()
    {
        ClipEventDef[][] events = [[], [new("walkStep", 0.5f, true)], [new("runStep", 0.5f, true)], [new("takeoff", 0f, false)], [], []];
        var rig = new Rig(Locomotion(T("*", "Move", conditions: new AnimationCondition("move", AnimationConditionOp.True))), events);
        rig.Params.SetFloat("speed", 1.4f); // 60% walk
        rig.Params.SetBool("move", true);
        rig.Step(0f);
        var fired = new List<string>();
        for (var i = 0; i < 20; i++) fired.AddRange(rig.Step(0.05f));
        Assert.Equal(["walkStep"], fired); // one pass of the synced cycle (0.8 s), one footstep

        rig.Params.SetFloat("speed", 1.6f);
        fired.Clear();
        for (var i = 0; i < 12; i++) fired.AddRange(rig.Step(0.05f));
        Assert.Equal(["runStep"], fired);

        // A transition into Jump: its event fires as it enters, from the target state.
        var jump = new Rig(Locomotion(), events);
        jump.Step(0.1f);
        jump.Params.SetTrigger("jump");
        Assert.Empty(jump.Step(0.1f)); // entered at 0: nothing crossed yet
        Assert.Equal(["takeoff"], jump.Step(0.1f));
        var e = jump.Animators.Events[0];
        Assert.Equal((jump.Entity, "Jump"), (e.Entity, e.Clip));
    }

    // ---------------------------------------------------------------- asset

    private const string GuideGraph = """
        {
          "type": "yeti.animation-graph",
          "version": 1,
          "data": {
            "Layers": [ { "Name": "Base", "Entry": "Locomotion",
              "States": [ { "Name": "Locomotion", "Tree": "Move" }, { "Name": "Jump", "Clip": "Jump", "Loop": false } ],
              "Transitions": [
                { "From": "*", "To": "Jump", "Conditions": [ { "Parameter": "jump", "Op": "True" } ], "Duration": 0.1 },
                { "From": "Jump", "To": "Locomotion", "ExitTime": 0.9, "Duration": 0.25 } ] } ],
            "BlendTrees": [ { "Name": "Move", "Kind": "Simple1D", "ParameterX": "speed", "Children": [
              { "Clip": "Idle", "Threshold": 0 }, { "Clip": "Walk", "Threshold": 2 }, { "Clip": "Run", "Threshold": 6 } ] } ]
          }
        }
        """;

    [Fact]
    public void The_graph_asset_round_trips_with_its_defaults()
    {
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var (data, _) = DataAssets.Parse(Encoding.UTF8.GetBytes(GuideGraph), "g", typeof(AnimationGraph), log);
        var graph = (AnimationGraph)data;
        var layer = graph.Layers![0];
        Assert.Equal(1f, layer.Weight); // defaults from the constructors
        Assert.Equal(1f, layer.States![0].Speed);
        Assert.True(layer.States[0].Loop);
        Assert.False(layer.States[1].Loop);
        Assert.Equal(0.9f, layer.Transitions![1].ExitTime);
        Assert.Null(layer.Transitions[0].ExitTime);
        Assert.Equal(AnimationConditionOp.True, layer.Transitions[0].Conditions![0].Op);
        Assert.Equal(AnimationBlendTreeKind.Simple1D, graph.BlendTrees![0].Kind);
        Assert.Empty(GraphPlan.Compile(graph, new Rig(graph).Clips).Problems);

        using var test = TestApp.Create();
        var assets = test.Get<DataAssets>();
        using var stream = new MemoryStream();
        assets.Write(stream, typeof(AnimationGraph), graph);
        var text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("\"type\": \"yeti.animation-graph\"", text);
        var (again, _) = DataAssets.Parse(stream.ToArray(), "g", typeof(AnimationGraph), log);
        using var second = new MemoryStream();
        assets.Write(second, typeof(AnimationGraph), again);
        Assert.Equal(text, Encoding.UTF8.GetString(second.ToArray())); // stable bytes
    }

    [Fact]
    public void A_hot_reloaded_graph_recompiles_and_keeps_the_current_state_by_name()
    {
        using var test = TestApp.Create();
        const string path = "robot" + AnimationGraph.Suffix;
        test.Files.Write(path, GuideGraph);
        var data = test.Get<DataAssets>();
        var handle = data.LoadNow<AnimationGraph>(path);
        var rig = new Rig(data.Get(handle));
        rig.Animators.Data = data;
        rig.Params.SetFloat("speed", 2f);
        rig.Step(0.1f);
        Assert.Equal("Locomotion", rig.Current);
        Close(1f, rig.Root.X); // Walk

        test.Files.Write(path, GuideGraph.Replace("{ \"Clip\": \"Walk\", \"Threshold\": 2 }", "{ \"Clip\": \"Run\", \"Threshold\": 2 }"));
        test.WaitForAssets();
        var reloaded = data.Get(handle);
        Assert.NotSame(rig.Graph, reloaded);
        rig.Graph = reloaded;
        var time = rig.Layer().NormalizedTime;
        rig.Step(0.1f);
        Assert.Equal("Locomotion", rig.Current); // kept by name, with its time
        Assert.True(rig.Layer().NormalizedTime > time);
        Close(2f, rig.Root.X); // now Run
    }

    [Fact]
    public void A_hot_reload_mid_crossfade_keeps_the_state_being_faded_to()
    {
        // A plain crossfade: Idle -> Walk, reloaded halfway.
        var rig = new Rig(Locomotion());
        rig.Step(0.1f);
        rig.Params.SetFloat("speed", 1f);
        rig.Step(0.05f);
        Assert.Equal(("Idle", "Walk"), (rig.Layer().State, rig.Layer().NextState));
        rig.Graph = Locomotion(); // a new asset object: recompiles and rebuilds the runtime
        rig.Step(0f);
        Assert.Equal("Walk", rig.Current);
        Assert.False(rig.Layer().InTransition);
        Close(1f, rig.Root.X); // no jump back to Idle

        // The target is gone from the reloaded graph: fall back to the source state.
        var gone = new Rig(Locomotion());
        gone.Step(0.1f);
        gone.Params.SetFloat("speed", 1f);
        gone.Step(0.05f);
        var withoutWalk = Locomotion();
        withoutWalk.Layers![0].States = withoutWalk.Layers[0].States!.Where(st => st.Name != "Walk").ToArray();
        withoutWalk.Layers[0].Transitions = withoutWalk.Layers[0].Transitions!.Where(t => t.From != "Walk" && t.To != "Walk").ToArray();
        gone.Graph = withoutWalk;
        gone.Step(0f);
        Assert.Equal("Idle", gone.Current);

        // An interrupted transition (fading from a frozen pose to Run): reloads into Run.
        var interrupted = new Rig(Locomotion(
            T("Idle", "Walk", 1f, interruption: AnimationInterruption.Next, conditions: new AnimationCondition("go", AnimationConditionOp.True)),
            T("Walk", "Run", 0.5f, conditions: new AnimationCondition("fast", AnimationConditionOp.True))));
        interrupted.Params.SetBool("go", true);
        interrupted.Step(0.1f);
        interrupted.Step(0.25f);
        interrupted.Params.SetBool("fast", true);
        interrupted.Step(0.1f);
        Assert.Equal((null, "Run"), (interrupted.Layer().State, interrupted.Layer().NextState));
        interrupted.Graph = Locomotion(
            T("Idle", "Walk", 1f, interruption: AnimationInterruption.Next, conditions: new AnimationCondition("go", AnimationConditionOp.True)),
            T("Walk", "Run", 0.5f, conditions: new AnimationCondition("fast", AnimationConditionOp.True)));
        interrupted.Step(0f);
        Assert.Equal("Run", interrupted.Current);
        Close(2f, interrupted.Root.X);
    }

    [Fact]
    public void Crossfades_and_blend_trees_blend_parent_relative_so_limbs_keep_their_length()
    {
        // "Left" turns the spine (and everything on it) +90° about Z, "Right" -90°: the head swings from (-1, 1) to
        // (1, 1). A model-space blend halfway would put the head on the spine (length 0); parent-relative, it's upright.
        static BonePose[] Turned(float angle)
        {
            var pose = BindPose();
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angle);
            var pivot = pose[1].Translation;
            for (var i = 1; i < pose.Length; i++)
            {
                pose[i].Translation = pivot + Vector3.Transform(pose[i].Translation - pivot, q);
                pose[i].Rotation = q;
            }
            return pose;
        }
        BonePose[][][] frames = [Clip(1f, _ => Turned(MathF.PI / 2)), Clip(1f, _ => Turned(-MathF.PI / 2))];
        var clips = new AnimationClipsAsset
        {
            Count = 2, Names = ["Left", "Right"], Managed = frames, Durations = [1f, 1f], BoneCounts = [Bones.Length, Bones.Length], FileEvents = [[], []],
        };
        var graph = new AnimationGraph
        {
            Layers =
            [
                new AnimationLayer
                {
                    Name = "Base", Entry = "Left", States = [S("Left", "Left"), S("Right", "Right"), S("Mix", tree: "Mix")],
                    Transitions = [T("Left", "Right", 1f, conditions: new AnimationCondition("go", AnimationConditionOp.True))],
                },
            ],
            BlendTrees =
            [
                new AnimationBlendTree
                {
                    Name = "Mix", Kind = AnimationBlendTreeKind.Simple1D, ParameterX = "x",
                    Children = [new AnimationBlendChild { Clip = "Left", Threshold = 0 }, new AnimationBlendChild { Clip = "Right", Threshold = 1 }],
                },
            ],
        };
        var plan = GraphPlan.Compile(graph, clips);
        var state = new GraphState();
        state.Build(plan, Bones, Parents, null);
        var runner = new GraphRunner();
        var parameters = new AnimationParameters();
        var bind = BindPose();
        var pose = new BonePose[Bones.Length];
        void Frame(float dt)
        {
            runner.Step(state, parameters, dt, null);
            runner.Pose(state, parameters, new GraphRunner.Skeleton(Parents, bind, []), pose);
        }

        Frame(0.1f);
        Close(new Vector3(-1, 1, 0), pose[2].Translation);
        parameters.SetBool("go", true);
        Frame(0.1f); // starts the 1 s crossfade
        Frame(0.5f);
        Close(0.5f, Animators.LayerState(state, 0).TransitionProgress);
        Close(1f, Vector3.Distance(pose[1].Translation, pose[2].Translation)); // the neck keeps its length...
        Close(new Vector3(0, 2, 0), pose[2].Translation); // ...halfway between the turns: upright

        GraphRunner.Play(state, 0, plan.Layers[0].FindState("Mix"), 0f, 0f);
        parameters.SetFloat("x", 0.5f);
        Frame(0.1f);
        Close(new Vector3(0, 2, 0), pose[2].Translation);
        Close(new Vector3(1, 1.5f, 0), pose[3].Translation); // Arm.L back at its bind place, not pulled to the spine

        // The plain animator's crossfade uses the same blend.
        var left = Turned(MathF.PI / 2);
        PoseMath.BlendParentRelative(left, Turned(-MathF.PI / 2), 0.5f, Parents, runner.PoolFor(Bones.Length));
        Close(new Vector3(0, 2, 0), left[2].Translation);
        Assert.Equal(0, runner.PoolFor(Bones.Length).InUse);
    }

    // ---------------------------------------------------------------- IK

    /// <summary>A straight three-bone limb up the Y axis: root at 0, middle at 1, end at 2.</summary>
    private static BonePose[] Limb() =>
        [new(Vector3.Zero, Quaternion.Identity, Vector3.One), new(Vector3.UnitY, Quaternion.Identity, Vector3.One), new(new Vector3(0, 2, 0), Quaternion.Identity, Vector3.One)];

    private static readonly int[] LimbParents = [-1, 0, 1];

    [Fact]
    public void Two_bone_ik_reaches_reachable_targets_and_keeps_bone_lengths()
    {
        var random = new Random(7);
        for (var i = 0; i < 50; i++)
        {
            var pose = Limb();
            var target = Vector3.Normalize(new Vector3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f))
                         * (0.2f + random.NextSingle() * 1.7f);
            Assert.True(IKSolver.SolveTwoBone(pose, LimbParents, 0, 1, 2, target, new Vector3(0, 0, 1), 1f, false, new BonePose[3]));
            Close(target, pose[2].Translation, 1e-3f);
            Close(1f, Vector3.Distance(pose[0].Translation, pose[1].Translation), 1e-4f);
            Close(1f, Vector3.Distance(pose[1].Translation, pose[2].Translation), 1e-4f);
        }
    }

    [Fact]
    public void The_pole_hint_picks_the_side_the_joint_bends_to()
    {
        foreach (var side in new[] { 1f, -1f })
        {
            var pose = Limb();
            IKSolver.SolveTwoBone(pose, LimbParents, 0, 1, 2, new Vector3(0, 1.2f, 0), new Vector3(0, 0.6f, 5 * side), 1f, false, new BonePose[3]);
            Assert.True(pose[1].Translation.Z * side > 0.5f, $"knee at {pose[1].Translation} for pole side {side}");
            Close(0f, pose[1].Translation.X, 1e-4f);
            Close(new Vector3(0, 1.2f, 0), pose[2].Translation);
        }
        // Without a pole, the limb keeps the plane the animation bends it in.
        var bent = Limb();
        bent[1].Translation = new Vector3(0.3f, 0.95f, 0);
        bent[2].Translation = new Vector3(0, 1.9f, 0);
        IKSolver.SolveTwoBone(bent, LimbParents, 0, 1, 2, new Vector3(0, 1.5f, 0), null, 1f, false, new BonePose[3]);
        Assert.True(bent[1].Translation.X > 0.3f);
    }

    [Fact]
    public void Unreachable_targets_straighten_the_limb_towards_them_without_stretching()
    {
        var pose = Limb();
        IKSolver.SolveTwoBone(pose, LimbParents, 0, 1, 2, new Vector3(10, 0, 0), null, 1f, false, new BonePose[3]);
        Close(new Vector3(2, 0, 0), pose[2].Translation, 1e-3f);
        Close(new Vector3(1, 0, 0), pose[1].Translation, 1e-2f);

        var half = Limb();
        IKSolver.SolveTwoBone(half, LimbParents, 0, 1, 2, new Vector3(10, 0, 0), null, 0.5f, false, new BonePose[3]);
        Assert.InRange(half[2].Translation.X, 0.5f, 1.9f); // partway
        var none = Limb();
        Assert.False(IKSolver.SolveTwoBone(none, LimbParents, 0, 1, 2, new Vector3(10, 0, 0), null, 0f, false, new BonePose[3]));
        Close(new Vector3(0, 2, 0), none[2].Translation);

        var kept = Limb();
        kept[2].Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f);
        IKSolver.SolveTwoBone(kept, LimbParents, 0, 1, 2, new Vector3(1, 1, 0), null, 1f, true, new BonePose[3]);
        Assert.True(Quaternion.Dot(Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f), kept[2].Rotation) > 0.9999f);
    }

    [Fact]
    public void Two_bone_ik_carries_an_end_bone_that_hangs_off_the_root()
    {
        // An IK-target rig (like the Sandbox3D robot): the foot (3) is a child of the root (0), not of the shin (2).
        int[] parents = [-1, 0, 1, 0];
        var footRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.4f);
        BonePose[] Rig() =>
        [
            new(new Vector3(0, 0.1f, 0), Quaternion.Identity, Vector3.One),
            new(new Vector3(0, 2, 0), Quaternion.Identity, Vector3.One),
            new(new Vector3(0, 1, 0), Quaternion.Identity, Vector3.One),
            new(Vector3.Zero, footRotation, Vector3.One),
        ];
        var target = new Vector3(0.4f, 0.5f, 0.2f);
        var pose = Rig();
        Assert.True(IKSolver.SolveTwoBone(pose, parents, 1, 2, 3, target, new Vector3(0, 1, 5), 1f, false, new BonePose[4]));
        Close(target, pose[3].Translation, 1e-3f); // the foot moved with the limb
        Close(1f, Vector3.Distance(pose[1].Translation, pose[2].Translation), 1e-4f);
        Close(1f, Vector3.Distance(pose[2].Translation, pose[3].Translation), 1e-3f);
        Assert.True(pose[2].Translation.Z > 0.1f, $"knee at {pose[2].Translation}"); // bent towards the pole
        Close(new Vector3(0, 0.1f, 0), pose[0].Translation); // the root bone stays put
        Assert.True(Quaternion.Dot(footRotation, pose[3].Rotation) > 0.9999f); // and the foot keeps its orientation

        // Half weight lands between the animated and the solved pose.
        var half = Rig();
        IKSolver.SolveTwoBone(half, parents, 1, 2, 3, target, new Vector3(0, 1, 5), 0.5f, false, new BonePose[4]);
        Assert.InRange(half[3].Translation.X, 0.05f, 0.35f);
    }

    [Fact]
    public void Look_at_turns_the_head_towards_the_target_within_its_limit_and_shares_the_turn()
    {
        var bind = BindPose();
        var pose = BindPose();
        Assert.True(IKSolver.SolveLookAt(pose, Parents, bind, 2, 1, new Vector3(0, 2, 10), Vector3.UnitZ, MathF.PI / 2, 1f));
        Assert.True(Quaternion.Dot(Quaternion.Identity, pose[2].Rotation) > 0.9999f); // already facing it

        IKSolver.SolveLookAt(pose, Parents, bind, 2, 1, new Vector3(10, 2, 0), Vector3.UnitZ, MathF.PI / 2, 1f);
        Close(Vector3.UnitX, Vector3.Transform(Vector3.UnitZ, pose[2].Rotation)); // 90° to the right

        var limited = BindPose();
        IKSolver.SolveLookAt(limited, Parents, bind, 2, 1, new Vector3(10, 2, 0), Vector3.UnitZ, MathF.PI / 6, 1f);
        Close(0.5f, Vector3.Transform(Vector3.UnitZ, limited[2].Rotation).X); // sin 30°

        var shared = BindPose();
        IKSolver.SolveLookAt(shared, Parents, bind, 2, 2, new Vector3(10, 2, 0), Vector3.UnitZ, MathF.PI / 2, 1f);
        Close(Vector3.UnitX, Vector3.Transform(Vector3.UnitZ, shared[2].Rotation), 1e-3f); // the head ends up turned all the way...
        Close(0.7071f, Vector3.Transform(Vector3.UnitZ, shared[1].Rotation).X, 1e-3f); // ...half of it from the spine
    }

    // ---------------------------------------------------------------- allocations

    [Fact]
    public void A_steady_state_graph_frame_allocates_nothing()
    {
        ClipEventDef[][] events = [[], [new("step", 0.5f, true)], [new("step", 0.5f, true)], [], [], [new("nod", 0.2f, true)]];
        var graph = Locomotion(T("Idle", "Move", 0.2f, conditions: new AnimationCondition("speed", AnimationConditionOp.Greater, 0.5f)));
        graph.Layers = [.. graph.Layers!,
            new AnimationLayer { Name = "Arm", MaskRoots = ["Arm.L"], Weight = 0.7f, States = [S("Wave", "Wave", mirror: true)] },
            new AnimationLayer { Name = "Nod", Blend = AnimationLayerBlend.Additive, States = [S("Nod", "Nod")] }];
        var rig = new Rig(graph, events);
        rig.Params.SetFloat("speed", 1.5f);
        var scratch = new BonePose[Bones.Length];
        for (var i = 0; i < 130; i++) Frame(i); // warm: a jump and back, every clip's events resolved once
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 130; i < 330; i++) Frame(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Frame(int i)
        {
            rig.Params.SetFloat("speed", 1.2f + (i % 10) * 0.05f);
            if (i % 50 == 0) rig.Params.SetTrigger("jump");
            rig.StepQuiet(1f / 60);
            IKSolver.SolveTwoBone(rig.Instance.Pose, Parents, 0, 1, 3, new Vector3(1.5f, 1, 0.5f), new Vector3(0, 0, 3), 0.8f, true, scratch);
            IKSolver.SolveLookAt(rig.Instance.Pose, Parents, rig.Instance.Bind, 2, 2, new Vector3(3, 2, 1), Vector3.UnitZ, 1f, 1f);
        }
    }
}
