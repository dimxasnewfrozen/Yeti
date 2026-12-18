using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <remarks>
/// <para><b>Animation graphs</b> (<see cref="AnimationGraphPlayer"/>). Each frame, in the same pass as plain
/// animators: the state machines step (time by delta × <see cref="Animator.Speed"/>, while <see cref="Animator.Playing"/>),
/// transitions start and finish, then the pose is built from the base layer and every weighted layer on its mask.
/// The graph data reloads under its handle; each layer keeps its current state by name across a reload (mid-crossfade,
/// the state it was fading to). Crossfades, blend trees and layers all blend in parent-relative space, so limbs keep
/// their lengths however different the poses are.</para>
/// <para><b>Events from graphs:</b> in each layer with a weight above 0, the state being entered fires (during a
/// transition, the target, like a crossfade's target clip), and inside a blend tree only the clip with the largest
/// weight fires, at its own times along the shared normalized time. So a walk/run blend with footsteps on both clips
/// fires each footstep once.</para>
/// <para><b>Mirroring</b> (<see cref="AnimationState.Mirror"/>) reflects a pose across the model's X = 0 plane, pairing
/// bones by name (<c>.L/.R</c>, <c>_L/_R</c>, <c>L_/R_</c>, <c>Left/Right</c>); it assumes the rig's bind pose is symmetric.</para>
/// <para><b>IK</b> (<see cref="TwoBoneIK"/>, <see cref="LookAtIK"/>) runs after every animator has posed and before
/// skinning, on both skinning paths, in <see cref="Phase.PostUpdate"/> after transform propagation: characters, targets
/// and poles are read from their <see cref="RenderMatrix"/> (interpolated when interpolation is on), the space the models
/// are drawn in. IK always starts from the animated pose: a pose that wasn't sampled again this frame (paused, no clip,
/// graph not loaded) has last frame's IK undone first, so IK never stacks on its own result.</para>
/// </remarks>
public sealed partial class Animators : IGraphEventSink
{
    private static readonly AnimationParameters s_noParameters;
    private readonly GraphRunner _runner = new();
    private readonly Dictionary<(int Graph, int Animations), GraphPlan> _plans = new();
    private readonly HashSet<string> _warned = [];
    private Entity _graphEntity;
    private int _graphAnimations, _budget;

    /// <summary>Where animation graphs are loaded from; found by the system (tests set it).</summary>
    internal DataAssets? Data { get; set; }

    /// <summary>
    /// The ray cast foot placement uses (<see cref="TwoBoneIK.PlaceOnGround"/>). Null (the default) turns foot placement
    /// off. Yeti.Client doesn't reference physics, so the game supplies it, e.g. from Yeti.Physics3D's ray cast. Called
    /// in <see cref="Phase.PostUpdate"/> (after transform propagation), once per grounded goal per frame; the ray starts
    /// from the foot where it is drawn (render space).
    /// </summary>
    public AnimationRaycast? Raycast { get; set; }

    /// <summary>The world's up direction for foot placement: rays are cast against it. Default +Y.</summary>
    public Vector3 Up { get; set; } = Vector3.UnitY;

    /// <summary>The number of layers of the entity's animation graph; 0 without one (or before its first frame).</summary>
    public int LayerCount(Entity entity) => TryGetGraph(entity, out var graph) ? graph.Layers.Length : 0;

    /// <summary>The index of the graph layer named <paramref name="name"/>, or -1.</summary>
    public int FindLayer(Entity entity, string name)
    {
        if (!TryGetGraph(entity, out var graph)) return -1;
        var layers = graph.Plan!.Layers;
        for (var i = 0; i < layers.Length; i++)
            if (string.Equals(layers[i].Name, name, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>
    /// The state of layer <paramref name="layer"/> of the entity's animation graph: the current state's name and normalized
    /// time, the transition in progress, and the layer's weight. False without a running graph or such a layer.
    /// </summary>
    public bool TryGetLayerState(Entity entity, int layer, out AnimationLayerState state)
    {
        state = default;
        if (!TryGetGraph(entity, out var graph) || (uint)layer >= (uint)graph.Layers.Length) return false;
        state = LayerState(graph, layer);
        return true;
    }

    /// <summary>
    /// Plays the state named <paramref name="state"/> on a graph layer now, crossfading over <paramref name="crossFade"/>
    /// seconds (0 switches at once), from <paramref name="normalizedTime"/>, regardless of transitions. False without a
    /// running graph, such a layer or such a state.
    /// </summary>
    public bool PlayState(Entity entity, string state, int layer = 0, float crossFade = 0.2f, float normalizedTime = 0f)
    {
        if (!TryGetGraph(entity, out var graph) || (uint)layer >= (uint)graph.Layers.Length) return false;
        var index = graph.Plan!.Layers[layer].FindState(state);
        if (index < 0) return false;
        GraphRunner.Play(graph, layer, index, crossFade, normalizedTime);
        return true;
    }

    /// <summary>
    /// Plays <paramref name="state"/> once on graph layer <paramref name="layer"/>, from its start, with the layer's weight
    /// following an envelope: up over <paramref name="fadeIn"/> seconds, held, and down over the last
    /// <paramref name="fadeOut"/> seconds of one pass, then 0 until the next one-shot (or <see cref="PlayState"/>, which
    /// gives the layer back its own weight). Calling it again restarts it. Meant for hit reactions on an
    /// <see cref="AnimationLayerBlend.Additive"/> layer (a flinch on top of whatever plays). False without a running
    /// graph, such a layer or such a state.
    /// </summary>
    public bool PlayOneShot(Entity entity, string state, int layer, float fadeIn = 0.05f, float fadeOut = 0.15f)
    {
        if (!TryGetGraph(entity, out var graph) || (uint)layer >= (uint)graph.Layers.Length) return false;
        var index = graph.Plan!.Layers[layer].FindState(state);
        if (index < 0) return false;
        GraphRunner.PlayOneShot(graph, layer, index, fadeIn, fadeOut);
        return true;
    }

    private bool TryGetGraph(Entity entity, out GraphState graph)
    {
        graph = null!;
        if (!TryGetInstance(entity, out var instance) || instance.Graph is not { Plan: not null } g || !entity.Has<AnimationGraphPlayer>()) return false;
        graph = g;
        return true;
    }

    internal static AnimationLayerState LayerState(GraphState graph, int layer)
    {
        var plan = graph.Plan!.Layers[layer];
        var runtime = graph.Layers[layer];
        string? Name(int s) => (uint)s < (uint)plan.States.Length ? plan.States[s].Name : null;
        return new AnimationLayerState(plan.Name, runtime.Frozen ? null : Name(runtime.Current.State), (float)runtime.Current.Time,
            Name(runtime.Next.State), runtime.InTransition ? (float)runtime.Next.Time : 0f, runtime.Progress, runtime.Weight);
    }

    // ---------------------------------------------------------------- per frame

    private void AnimateGraph(SkinInstance instance, Entity entity, ref Animator animator, ref AnimationGraphPlayer player, AnimationClipsAsset clips, float dt)
    {
        if (Data == null || !Data.TryGet(player.Graph, out var graph) || graph == null) return; // not loaded yet: keep the pose
        ref readonly var parameters = ref entity.Has<AnimationParameters>() ? ref entity.Get<AnimationParameters>() : ref s_noParameters;
        var state = StepGraph(instance, entity, player.Graph.Id, graph, animator.Animations.Id, clips, parameters, animator.Playing ? dt * animator.Speed : 0f);
        PoseGraph(instance, state, parameters);
        instance.LastIndex = -1; // the animator's own path samples afresh if the graph goes away
        if (state.Layers.Length > 0)
        {
            var base0 = state.Layers[0];
            player.State = base0.InTransition ? state.Plan!.Layers[0].States[base0.Next.State].Name
                : base0.Current.State >= 0 ? state.Plan!.Layers[0].States[base0.Current.State].Name : null;
            player.NormalizedTime = (float)(base0.InTransition ? base0.Next.Time : base0.Current.Time);
        }
    }

    /// <summary>
    /// The clock side of one graph's frame, without raylib: (re)builds the runtime when the graph, the clips or the
    /// skeleton changed, steps the state machines by <paramref name="dt"/> and collects the events crossed.
    /// </summary>
    internal GraphState StepGraph(SkinInstance instance, Entity entity, int graphId, AnimationGraph graph, int animationsId, AnimationClipsAsset clips,
        in AnimationParameters parameters, float dt)
    {
        var plan = PlanFor(graphId, graph, animationsId, clips);
        var state = instance.Graph ??= new GraphState();
        if (!ReferenceEquals(state.Plan, plan) || state.Bones != instance.BoneNames.Length) BuildGraph(instance, state, plan, clips);
        _graphEntity = entity;
        _graphAnimations = animationsId;
        _budget = _maxEvents;
        if (instance.Setup is { } setup) setup.HasDelta = false;
        _runner.Step(state, parameters, dt, this, instance.Setup);
        return state;
    }

    /// <summary>Poses <paramref name="instance"/> from its graph (model space) and marks it for skinning.</summary>
    internal void PoseGraph(SkinInstance instance, GraphState state, in AnimationParameters parameters)
    {
        if (instance.Pose.Length == 0) return;
        _runner.Pose(state, parameters, new GraphRunner.Skeleton(instance.Parents, instance.Bind, instance.Partners ?? [], instance.Setup), instance.Pose);
        instance.Dirty = true;
        instance.Repose = false;
        instance.IKFrame = 0; // freshly posed: no IK on it
    }

    /// <summary>The compiled graph for a graph asset and clip set, recompiled when either reloads; problems are logged once.</summary>
    private GraphPlan PlanFor(int graphId, AnimationGraph graph, int animationsId, AnimationClipsAsset clips)
    {
        if (_plans.TryGetValue((graphId, animationsId), out var plan) && ReferenceEquals(plan.Source, graph) && ReferenceEquals(plan.Clips, clips))
            return plan;
        plan = GraphPlan.Compile(graph, clips);
        _plans[(graphId, animationsId)] = plan;
        foreach (var problem in plan.Problems) Log?.LogWarning("Animation graph {Graph}: {Problem}", graphId, problem);
        return plan;
    }

    private void BuildGraph(SkinInstance instance, GraphState state, GraphPlan plan, AnimationClipsAsset clips)
    {
        if (plan.UsesMirror && instance.Partners == null) instance.Partners = PoseMath.MirrorPartners(instance.BoneNames);
        state.Build(plan, instance.BoneNames, instance.Parents, bone => WarnOnce($"An animation graph layer mask names bone '{bone}', which the model doesn't have."));
        var expected = instance.Setup?.Retarget?.SourceBones ?? instance.BoneNames.Length;
        for (var i = 0; i < clips.Count && i < clips.BoneCounts.Length; i++)
            if (clips.BoneCounts[i] != expected)
            {
                WarnOnce($"Animation clip '{clips.Names[i]}' has {clips.BoneCounts[i]} bones but the model has {instance.BoneNames.Length}; graph states playing it show the bind pose.");
                break;
            }
    }

    private void WarnOnce(string message)
    {
        if (_warned.Add(message)) Log?.LogWarning("{Message}", message);
    }

    int IGraphEventSink.Budget => _budget;

    int IGraphEventSink.Fire(AnimationClipsAsset clips, int clip, double previous, double time, bool loop, int max)
    {
        if ((uint)clip >= (uint)clips.Count) return 0;
        var (times, names) = ClipEvents(_graphAnimations, clips, clip);
        if (times.Length == 0) return 0;
        var duration = clips.Duration(clip);
        var start = GraphRunner.ClipSeconds(previous, duration, loop);
        var end = GraphRunner.ClipSeconds(time, duration, loop);
        _hits.Clear();
        EventTiming.Collect(times, start, end, (float)((time - previous) * duration), duration, loop, max, _hits);
        AddHits(_graphEntity, clips.Names[clip], times, names);
        _budget -= _hits.Count;
        return _hits.Count;
    }

    // ---------------------------------------------------------------- IK

    internal void ApplyIK(Query<TwoBoneIK>? twoBone, Query<LookAtIK>? lookAt)
    {
        if (twoBone != null)
            foreach (var chunk in twoBone.Chunks)
            {
                var goals = chunk.Span1;
                for (var i = 0; i < chunk.Length; i++) SolveTwoBone(goals[i]);
            }
        if (lookAt != null)
            foreach (var chunk in lookAt.Chunks)
            {
                var goals = chunk.Span1;
                for (var i = 0; i < chunk.Length; i++) SolveLookAt(goals[i]);
            }
    }

    /// <summary>The character's pose for IK this frame: posed this frame and drawable.</summary>
    private bool TryGetPosed(Entity character, out SkinInstance instance)
    {
        instance = null!;
        return character.IsAlive && _byEntity.TryGetValue(character.Id, out instance!) && instance.Owner == character && instance.IsValid
               && instance.Stamp == _frame && instance.Pose.Length > 0;
    }

    /// <summary>
    /// Render space to the pose's model space: the inverse of the model file's root transform times the matrix the model
    /// is drawn with (<see cref="RenderMatrix"/>, interpolated), so a solved bone lands where the target is drawn.
    /// </summary>
    internal static bool WorldToModel(SkinInstance instance, Entity character, out Matrix4x4 toModel, out Matrix4x4 toWorld)
    {
        toWorld = instance.Source!.Transform * DrawMatrix(character);
        return Matrix4x4.Invert(toWorld, out toModel);
    }

    /// <summary>
    /// The matrix an entity is drawn with: its <see cref="RenderMatrix"/> once transform propagation gave it one (IK runs
    /// after propagation), otherwise its world matrix from the transform chain.
    /// </summary>
    private static Matrix4x4 DrawMatrix(Entity entity) =>
        entity.TryGet<RenderMatrix>(out var render) ? render.Value
        : entity.Has<Transform3D>() || entity.Has<Transform2D>() ? entity.ComputeWorldMatrix()
        : entity.TryGet<WorldMatrix>(out var world) ? world.Value : Matrix4x4.Identity;

    /// <summary>A target or pole entity's position where it is drawn (see <see cref="DrawMatrix"/>).</summary>
    private static Vector3 WorldPosition(Entity entity) =>
        entity.Has<RenderMatrix>() || entity.Has<Transform3D>() || entity.Has<Transform2D>() || entity.Has<WorldMatrix>()
            ? DrawMatrix(entity).Translation : Vector3.Zero;

    private void SolveTwoBone(in TwoBoneIK goal)
    {
        if (!(goal.Weight > 0f) || !TryGetPosed(goal.Character, out var instance)) return;
        var end = instance.Bone(goal.Bone);
        var mid = end < 0 ? -1 : goal.MidBone != null ? instance.Bone(goal.MidBone) : instance.Parents[end];
        var root = mid < 0 ? -1 : goal.RootBone != null ? instance.Bone(goal.RootBone) : instance.Parents[mid];
        if (root < 0 || !WorldToModel(instance, goal.Character, out var toModel, out var toWorld)) return;
        BeginIK(instance); // before reading the animated foot: an unsampled pose still carries last frame's IK

        Vector3 target;
        if (goal.PlaceOnGround)
        {
            if (Raycast == null) return;
            var up = Up.LengthSquared() > 0 ? Vector3.Normalize(Up) : Vector3.UnitY;
            var foot = Vector3.Transform(instance.Pose[end].Translation, toWorld);
            var origin = foot + up * goal.RayAbove;
            if (!Raycast(origin, -up, Math.Max(goal.RayAbove + goal.RayBelow, 0f), out var hit)) return;
            // Keep the foot's animated height above the character's ground plane (ankle height, a lifted step).
            var lift = Math.Max(Vector3.Dot(foot - toWorld.Translation, up), 0f);
            target = hit + up * lift;
        }
        else
        {
            target = goal.TargetEntity.IsAlive ? WorldPosition(goal.TargetEntity) : goal.Target;
        }
        Vector3? pole = goal.PoleEntity.IsAlive ? WorldPosition(goal.PoleEntity) : goal.Pole;

        var pool = _runner.PoolFor(instance.Pose.Length);
        var scratch = pool.Rent();
        var solved = IKSolver.SolveTwoBone(instance.Pose, instance.Parents, root, mid, end, Vector3.Transform(target, toModel),
            pole is { } p ? Vector3.Transform(p, toModel) : null, goal.Weight, goal.KeepEndRotation, scratch);
        pool.Return();
        if (solved) instance.Dirty = instance.Repose = true;
    }

    private void SolveLookAt(in LookAtIK goal)
    {
        if (!(goal.Weight > 0f) || !TryGetPosed(goal.Character, out var instance)) return;
        var bone = instance.Bone(goal.Bone);
        if (bone < 0 || !WorldToModel(instance, goal.Character, out var toModel, out _)) return;
        var target = goal.TargetEntity.IsAlive ? WorldPosition(goal.TargetEntity) : goal.Target;
        BeginIK(instance);
        if (IKSolver.SolveLookAt(instance.Pose, instance.Parents, instance.Bind, bone, goal.ChainLength, Vector3.Transform(target, toModel),
                goal.Forward, goal.MaxAngle * (MathF.PI / 180f), goal.Weight))
            instance.Dirty = instance.Repose = true;
    }
}
