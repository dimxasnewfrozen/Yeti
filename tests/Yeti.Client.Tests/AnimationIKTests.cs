using System.Numerics;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// IK through <see cref="Animators"/> (not just the solvers): IK never stacks on its own result when a pose isn't
/// sampled again, it works in render space (the interpolated <see cref="RenderMatrix"/>), and non-finite inputs leave
/// the pose alone. No GPU: the pose is managed, and GPU-mode instances skin without a bone texture.
/// </summary>
public sealed class AnimationIKTests : IDisposable
{
    // Root(0) -> Spine(1) -> Head(2), Arm.L(3), Arm.R(4).
    private static readonly string[] Bones = ["Root", "Spine", "Head", "Arm.L", "Arm.R"];
    private static readonly int[] Parents = [-1, 0, 1, 1, 1];
    private static readonly Vector3[] BindPositions = [Vector3.Zero, new(0, 1, 0), new(0, 2, 0), new(1, 1.5f, 0), new(-1, 1.5f, 0)];

    private static BonePose[] BindPose() => BindPositions.Select(p => new BonePose(p, Quaternion.Identity, Vector3.One)).ToArray();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "yeti-ik-" + Guid.NewGuid().ToString("N"));
    private readonly App _app = new(new AppConfig { DefaultPlugins = DefaultPlugins.None });
    private readonly AssetServer _assets;
    private readonly Animators _animators;

    public AnimationIKTests()
    {
        Directory.CreateDirectory(_root);
        _assets = new AssetServer(new AssetConfig { Root = _root, HotReload = false });
        _animators = new Animators(new Models(new Window("t", 8, 8), _assets));
    }

    public void Dispose()
    {
        _assets.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    /// <summary>A clip set with one clip ("Idle", the bind pose), served for <c>*.clips</c> files.</summary>
    private sealed class ClipsLoader : IAssetLoader<AnimationClipsAsset>
    {
        public IReadOnlyList<string> Extensions => [".clips"];

        public AnimationClipsAsset LoadOnWorker(AssetLoadContext context) => new()
        {
            Count = 1, Names = ["Idle"], Durations = [1f], BoneCounts = [Bones.Length], FileEvents = [[]],
            Managed = [Enumerable.Range(0, 61).Select(_ => BindPose()).ToArray()],
        };

        public void Unload(AnimationClipsAsset asset) { }
    }

    private SkinInstance Character(out Entity entity, Matrix4x4? render = null)
    {
        entity = render is { } r
            ? _app.World.CreateEntity(new Transform3D(Vector3.Zero), new RenderMatrix { Value = r })
            : _app.World.CreateEntity(new Transform3D(Vector3.Zero));
        var instance = new SkinInstance
        {
            Owner = entity, Source = new ModelAsset(), Mode = SkinningMode.Gpu, BoneNames = Bones, Parents = Parents,
            Bind = BindPose(), Pose = BindPose(), Scratch = new BonePose[Bones.Length], Rows = new Vector4[Bones.Length * SkinningMath.RowsPerBone],
        };
        _animators.Track(instance);
        return instance;
    }

    private static float HeadTurnDegrees(SkinInstance instance)
    {
        var facing = Vector3.Transform(Vector3.UnitZ, instance.Pose[2].Rotation);
        return MathF.Acos(Math.Clamp(Vector3.Dot(facing, Vector3.UnitZ), -1f, 1f)) * 180f / MathF.PI;
    }

    public enum Unsampled { NoClipSet, UnknownClip, GraphNotLoaded }

    [Theory]
    [InlineData(Unsampled.NoClipSet)]
    [InlineData(Unsampled.UnknownClip)]
    [InlineData(Unsampled.GraphNotLoaded)]
    public void Look_at_stays_within_its_limit_and_weight_when_the_pose_is_never_resampled(Unsampled why)
    {
        var clipsId = 12345; // not loaded: no clip set
        if (why != Unsampled.NoClipSet)
        {
            _assets.Register(new ClipsLoader(), replace: true);
            File.WriteAllText(Path.Combine(_root, "rig.clips"), "");
            clipsId = _assets.LoadNow<AnimationClipsAsset>("rig.clips");
        }
        var instance = Character(out var entity);
        var animator = new Animator(ModelAnimations.FromAssetId(clipsId), why == Unsampled.UnknownClip ? "NoSuchClip" : "Idle");
        if (why == Unsampled.GraphNotLoaded) entity.Add(new AnimationGraphPlayer(DataAsset<AnimationGraph>.FromAssetId(777)));
        // 90° to the right; limited to 30° at half weight: 15°, every frame.
        _app.World.CreateEntity(new LookAtIK(entity, "Head") { Target = new Vector3(10, 2, 0), MaxAngle = 30f, Weight = 0.5f });
        var lookAt = _app.World.Query<LookAtIK>();

        for (var frame = 0; frame < 120; frame++)
        {
            _animators.BeginFrame();
            _animators.PoseInstance(instance, entity, ref animator, 1f / 60);
            _animators.Finish(null, lookAt);
            Assert.InRange(HeadTurnDegrees(instance), 14.9f, 15.1f);
        }
    }

    [Fact]
    public void A_removed_goal_puts_back_the_animated_pose_of_an_unsampled_character()
    {
        var instance = Character(out var entity);
        var animator = new Animator(ModelAnimations.FromAssetId(4242), "Idle"); // never sampled
        var goal = _app.World.CreateEntity(new LookAtIK(entity, "Head") { Target = new Vector3(10, 2, 0) });
        var lookAt = _app.World.Query<LookAtIK>();
        _animators.BeginFrame();
        _animators.PoseInstance(instance, entity, ref animator, 1f / 60);
        _animators.Finish(null, lookAt);
        Assert.InRange(HeadTurnDegrees(instance), 69.9f, 70.1f);

        goal.Delete();
        _animators.BeginFrame();
        _animators.PoseInstance(instance, entity, ref animator, 1f / 60);
        _animators.Finish(null, lookAt);
        Assert.InRange(HeadTurnDegrees(instance), 0f, 0.01f);
    }

    [Fact]
    public void Ik_solves_in_render_space_so_the_limb_meets_the_target_where_both_are_drawn()
    {
        // Interpolation on: the character is simulated at the origin but drawn at x = 5 (its RenderMatrix), and the
        // target is simulated at x = 100 but drawn at (5.5, 1.5, 0.3). The hand must meet the drawn target.
        var drawn = Matrix4x4.CreateTranslation(5, 0, 0);
        var instance = Character(out var entity, drawn);
        var animator = new Animator(ModelAnimations.FromAssetId(4242), "Idle");
        var targetDrawn = new Vector3(5.5f, 1.5f, 0.3f);
        var target = _app.World.CreateEntity(new Transform3D(new Vector3(100, 1.5f, 0.3f)), new RenderMatrix { Value = Matrix4x4.CreateTranslation(targetDrawn) });
        var reach = _app.World.CreateEntity(new TwoBoneIK(entity, "Head") { TargetEntity = target, Pole = new Vector3(5, 1, 5) });
        var twoBone = _app.World.Query<TwoBoneIK>();

        _animators.BeginFrame();
        _animators.PoseInstance(instance, entity, ref animator, 1f / 60);
        _animators.Finish(twoBone, null);
        var hand = Vector3.Transform(instance.Pose[2].Translation, drawn);
        Assert.True(Vector3.Distance(targetDrawn, hand) < 1e-3f, $"hand drawn at {hand}, target drawn at {targetDrawn}");

        // Foot placement casts from the foot where it is drawn, not where it is simulated.
        reach.Delete();
        var origins = new List<Vector3>();
        _animators.Raycast = (Vector3 origin, Vector3 direction, float distance, out Vector3 point) =>
        {
            origins.Add(origin);
            point = origin - new Vector3(0, 1, 0);
            return true;
        };
        _app.World.CreateEntity(new TwoBoneIK(entity, "Arm.L") { MidBone = "Spine", RootBone = "Root", PlaceOnGround = true });
        _animators.BeginFrame();
        _animators.PoseInstance(instance, entity, ref animator, 1f / 60);
        _animators.Finish(twoBone, null);
        Assert.Single(origins);
        Assert.Equal(6f, origins[0].X, 3); // Arm.L at x = 1 in the model, drawn 5 to the right
    }

    [Fact]
    public void Non_finite_ik_inputs_leave_the_pose_alone()
    {
        var bind = BindPose();
        var pose = BindPose();
        Assert.False(IKSolver.SolveLookAt(pose, Parents, bind, 2, 1, new Vector3(10, 2, 0), Vector3.UnitZ, float.NaN, 1f));
        Assert.False(IKSolver.SolveLookAt(pose, Parents, bind, 2, 1, new Vector3(float.NaN, 2, 0), Vector3.UnitZ, 1f, 1f));
        Assert.False(IKSolver.SolveLookAt(pose, Parents, bind, 2, 1, new Vector3(10, 2, 0), new Vector3(float.PositiveInfinity, 0, 0), 1f, 1f));
        Assert.False(IKSolver.SolveLookAt(pose, Parents, bind, 2, 1, new Vector3(10, 2, 0), Vector3.UnitZ, 1f, float.NaN));
        Assert.Equal(bind, pose);
        // An infinite limit is no limit.
        Assert.True(IKSolver.SolveLookAt(pose, Parents, bind, 2, 1, new Vector3(10, 2, 0), Vector3.UnitZ, float.PositiveInfinity, 1f));
        Assert.InRange(Vector3.Transform(Vector3.UnitZ, pose[2].Rotation).X, 0.999f, 1.001f);

        // A NaN pole is ignored as if there were none: the limb still reaches, with finite bones.
        int[] limb = [-1, 0, 1];
        BonePose[] Limb() => [new(Vector3.Zero, Quaternion.Identity, Vector3.One), new(Vector3.UnitY, Quaternion.Identity, Vector3.One), new(new Vector3(0, 2, 0), Quaternion.Identity, Vector3.One)];
        foreach (var pole in new[] { new Vector3(float.NaN, 0, 0), new Vector3(0, float.PositiveInfinity, 0) })
        {
            var arm = Limb();
            Assert.True(IKSolver.SolveTwoBone(arm, limb, 0, 1, 2, new Vector3(1, 1, 0), pole, 1f, false, new BonePose[3]));
            foreach (var bone in arm)
            {
                Assert.True(float.IsFinite(bone.Translation.X) && float.IsFinite(bone.Translation.Y) && float.IsFinite(bone.Translation.Z));
                Assert.True(float.IsFinite(bone.Rotation.W));
            }
            Assert.True(Vector3.Distance(new Vector3(1, 1, 0), arm[2].Translation) < 1e-3f);
        }
        var still = Limb();
        Assert.False(IKSolver.SolveTwoBone(still, limb, 0, 1, 2, new Vector3(float.NaN, 1, 0), null, 1f, false, new BonePose[3]));
        Assert.Equal(Limb(), still);
    }
}
