using Yeti.Animation;

namespace Yeti.Graphics;

/// <summary>Where one state of a layer is: its index and normalized time (0..1 per pass; loops keep counting).</summary>
internal struct StateClock
{
    public int State;
    public double Time;
    public double Previous;

    public static StateClock At(int state, double time) => new() { State = state, Time = time, Previous = time };
    public static readonly StateClock None = new() { State = -1 };
}

/// <summary>One layer's runtime state.</summary>
internal sealed class LayerRuntime
{
    public StateClock Current = StateClock.None, Next = StateClock.None;

    /// <summary>The current side of the transition is a frozen pose (<see cref="FrozenPose"/>): a transition was interrupted.</summary>
    public bool Frozen;

    public PlanTransition? Active;
    public int SourceState = -1;
    public float Elapsed, Duration;

    /// <summary>The effective weight this frame.</summary>
    public float Weight = 1f;

    /// <summary>A one-shot (<see cref="Animators.PlayOneShot"/>) owns the weight: it rises, holds and falls over one pass of <see cref="EnvelopeState"/>.</summary>
    public bool OneShot;
    public int EnvelopeState = -1;
    public double EnvelopeStart;
    public float EnvelopeIn, EnvelopeOut, EnvelopeElapsed;

    /// <summary>Per bone, 0..1; null: every bone.</summary>
    public float[]? Mask;

    /// <summary>This layer's pose last frame (model space), and the snapshot an interruption fades from.</summary>
    public BonePose[] Last = [], FrozenPose = [];
    public bool HasLast;

    public bool InTransition => Next.State >= 0;
    public float Progress => InTransition && Duration > 0 ? Math.Clamp(Elapsed / Duration, 0f, 1f) : 0f;
}

/// <summary>One entity's graph runtime: per-layer states and the triggers it has consumed.</summary>
internal sealed class GraphState
{
    public GraphPlan? Plan;
    public int Bones = -1;
    public LayerRuntime[] Layers = [];

    /// <summary>Per parameter slot: the trigger count consumed, and the name it was seen under.</summary>
    public readonly int[] Consumed = new int[AnimationParameters.Capacity];
    public readonly string?[] TriggerNames = new string?[AnimationParameters.Capacity];
    public bool TriggersSeen;

    /// <summary>
    /// Builds the runtime for <paramref name="plan"/> on a skeleton. Layers whose state still exists by name (a hot
    /// reload) keep it and its time; the rest start in their entry state. A layer caught mid-transition keeps the state
    /// it was fading <i>to</i> (the source, or the frozen pose of an interrupted transition, is dropped), falling back
    /// to the source state if the target is gone.
    /// </summary>
    public void Build(GraphPlan plan, ReadOnlySpan<string> boneNames, ReadOnlySpan<int> parents, Action<string>? unknownBone)
    {
        var old = Plan;
        var oldLayers = Layers;
        Plan = plan;
        Bones = boneNames.Length;
        Layers = new LayerRuntime[plan.Layers.Length];
        for (var l = 0; l < plan.Layers.Length; l++)
        {
            var layer = plan.Layers[l];
            var runtime = new LayerRuntime
            {
                Last = new BonePose[Bones], FrozenPose = new BonePose[Bones],
                Mask = l == 0 ? null : PoseMath.Mask(boneNames, parents, layer.MaskBones, layer.MaskRoots, unknownBone),
            };
            var start = layer.States.Length > 0 ? StateClock.At(layer.Entry, 0) : StateClock.None;
            if (old != null && l < oldLayers.Length && l < old.Layers.Length && oldLayers[l] is { } previous)
            {
                var oldStates = old.Layers[l].States;
                int Keep(in StateClock clock) =>
                    clock.State >= 0 && clock.State < oldStates.Length ? layer.FindState(oldStates[clock.State].Name) : -1;
                var kept = previous.InTransition ? Keep(previous.Next) : -1;
                if (kept >= 0) start = StateClock.At(kept, previous.Next.Time);
                else if (!previous.Frozen && (kept = Keep(previous.Current)) >= 0) start = StateClock.At(kept, previous.Current.Time);
            }
            runtime.Current = start;
            Layers[l] = runtime;
        }
    }

    public void SyncTriggers(in AnimationParameters parameters)
    {
        for (var i = 0; i < AnimationParameters.Capacity; i++)
        {
            ref readonly var p = ref parameters.Slot(i);
            if (p.Type != AnimationParameterType.Trigger)
            {
                TriggerNames[i] = null;
                continue;
            }
            if (ReferenceEquals(TriggerNames[i], p.Name) || string.Equals(TriggerNames[i], p.Name, StringComparison.Ordinal)) continue;
            // A trigger seen for the first time: one present when the graph started (a late join, a reload) counts as
            // consumed; one that appears later fires if it's been set (once, however often).
            TriggerNames[i] = p.Name;
            Consumed[i] = TriggersSeen ? p.Cancelled : p.Int;
        }
        TriggersSeen = true;
    }

    public bool Pending(in AnimationParameters parameters, int slot)
    {
        ref readonly var p = ref parameters.Slot(slot);
        return p.Type == AnimationParameterType.Trigger && unchecked(p.Int - Consumed[slot]) > 0 && unchecked(p.Int - p.Cancelled) > 0;
    }
}

/// <summary>
/// Runs animation graphs: the state machine step (time, transitions, triggers, events) and the pose (blend trees,
/// layers, masks). One per <see cref="Animators"/>; holds the scratch it reuses (weight stack, pose pools) so a
/// steady-state frame allocates nothing.
/// </summary>
internal sealed class GraphRunner
{
    /// <summary>Weights below this don't sample their clip.</summary>
    public const float MinWeight = 1e-4f;

    /// <summary>A motion without length (an empty state, a one-keyframe clip) advances as if it were 1 s long.</summary>
    public const float FallbackLength = 1f;

    private readonly Dictionary<int, PosePool> _pools = new();
    private float[] _weights = new float[64];
    private int _weightTop;

    /// <summary>The pool for <paramref name="bones"/> bones.</summary>
    public PosePool PoolFor(int bones)
    {
        if (!_pools.TryGetValue(bones, out var pool)) _pools[bones] = pool = new PosePool(bones);
        return pool;
    }

    // ---------------------------------------------------------------- step

    /// <summary>
    /// One frame of the state machines: advances every layer's clocks by <paramref name="dt"/> (already scaled by the
    /// animator's speed), finishes and starts transitions, consumes triggers, updates layer weights, and fires the
    /// events crossed by each weighted layer's target state into <paramref name="events"/>.
    /// </summary>
    public void Step(GraphState graph, in AnimationParameters parameters, float dt, IGraphEventSink? events, PoseSetup? setup = null)
    {
        var plan = graph.Plan!;
        _plan = plan;
        graph.SyncTriggers(parameters);
        var budget = events?.Budget ?? 0;
        for (var l = 0; l < graph.Layers.Length; l++)
        {
            var layer = plan.Layers[l];
            var runtime = graph.Layers[l];
            if (layer.States.Length == 0) continue;
            runtime.Weight = l == 0 ? 1f : layer.Weight * (layer.WeightParameter is { } wp ? Math.Clamp(parameters.GetFloat(wp), 0f, 1f) : 1f);

            if (!runtime.Frozen) Advance(ref runtime.Current, layer, parameters, dt);
            if (runtime.InTransition)
            {
                Advance(ref runtime.Next, layer, parameters, dt);
                runtime.Elapsed += MathF.Abs(dt);
                if (runtime.Elapsed >= runtime.Duration) Finish(runtime);
            }
            if (Choose(graph, runtime, layer, parameters) is { } transition) Start(runtime, transition);
            if (runtime.OneShot) runtime.Weight *= Envelope(runtime, layer, parameters, dt);
            if (l == 0 && setup is { RootBone: >= 0 }) RootStep(runtime, layer, parameters, setup);

            if (events != null && runtime.Weight > 0f && budget > 0)
            {
                var clock = runtime.InTransition ? runtime.Next : runtime.Frozen ? StateClock.None : runtime.Current;
                if (clock.State >= 0 && clock.Time != clock.Previous)
                {
                    var state = layer.States[clock.State];
                    var clip = DominantClip(plan, state.Motion, parameters);
                    if (clip >= 0) budget -= events.Fire(plan.Clips, clip, clock.Previous, clock.Time, state.Loop, budget);
                }
            }
        }
    }

    /// <summary>A one-shot layer's weight envelope this frame: up over <c>EnvelopeIn</c>, down over the last <c>EnvelopeOut</c> seconds of one pass, then 0.</summary>
    private float Envelope(LayerRuntime runtime, PlanLayer layer, in AnimationParameters parameters, float dt)
    {
        runtime.EnvelopeElapsed += MathF.Abs(dt);
        var clock = runtime.InTransition ? runtime.Next : runtime.Current;
        if (clock.State != runtime.EnvelopeState || runtime.EnvelopeState < 0) return 0f;
        var state = layer.States[clock.State];
        var speed = MathF.Abs(state.Speed * (state.SpeedParameter is { } sp ? parameters.GetFloat(sp) : 1f));
        var length = speed > 1e-6f ? Length(state.Motion, parameters) / speed : float.PositiveInfinity;
        var pass = Math.Abs(clock.Time - runtime.EnvelopeStart);
        if (pass >= 1d) return 0f;
        var rise = runtime.EnvelopeIn > 0f ? Math.Min(runtime.EnvelopeElapsed / runtime.EnvelopeIn, 1f) : 1f;
        var remaining = (float)((1d - pass) * length);
        var fall = runtime.EnvelopeOut > 0f ? Math.Min(remaining / runtime.EnvelopeOut, 1f) : 1f;
        return Math.Clamp(rise * fall, 0f, 1f);
    }

    /// <summary>
    /// The base layer's root motion this frame into <paramref name="setup"/>: the playing state's, or during a transition
    /// both states' blended by its progress (a frozen side contributes none). Only states with root motion on extract.
    /// </summary>
    private void RootStep(LayerRuntime runtime, PlanLayer layer, in AnimationParameters parameters, PoseSetup setup)
    {
        var delta = RootDelta.Zero;
        if (runtime.InTransition)
        {
            var p = runtime.Progress;
            if (!runtime.Frozen) delta = StateDelta(layer, runtime.Current, parameters, setup) * (1f - p);
            delta += StateDelta(layer, runtime.Next, parameters, setup) * p;
        }
        else if (!runtime.Frozen)
        {
            delta = StateDelta(layer, runtime.Current, parameters, setup);
        }
        setup.Delta = delta;
        setup.HasDelta = true;
    }

    private RootDelta StateDelta(PlanLayer layer, in StateClock clock, in AnimationParameters parameters, PoseSetup setup)
    {
        if (clock.State < 0 || clock.Time == clock.Previous) return RootDelta.Zero;
        var state = layer.States[clock.State];
        return state.RootMotion ? MotionDelta(state.Motion, clock.Previous, clock.Time, state.Loop, parameters, setup) : RootDelta.Zero;
    }

    /// <summary>A motion's root motion between two normalized times: a clip's own, a tree's weighted by its children's weights.</summary>
    internal RootDelta MotionDelta(GraphMotion motion, double from, double to, bool loop, in AnimationParameters parameters, PoseSetup setup)
    {
        RootDelta delta;
        if (motion.Clip >= 0 && motion.Clip < _plan.Clips.Count)
        {
            var d = _plan.Clips.Duration(motion.Clip);
            delta = loop ? ClipSampling.Delta(_plan.Clips, motion.Clip, from * d, to * d, true, setup)
                : ClipSampling.Delta(_plan.Clips, motion.Clip, Math.Clamp(from, 0, 1) * d, Math.Clamp(to, 0, 1) * d, false, setup);
        }
        else if (motion.Tree >= 0)
        {
            var tree = _plan.Trees[motion.Tree];
            var n = tree.Children.Length;
            var start = PushWeights(tree, parameters);
            delta = RootDelta.Zero;
            for (var c = 0; c < n; c++)
            {
                var w = _weights[start + c];
                if (w > MinWeight) delta += MotionDelta(tree.Children[c].Motion, from, to, loop, parameters, setup) * w;
            }
            PopWeights(n);
        }
        else
        {
            return RootDelta.Zero;
        }
        return motion.Mirror ? delta.Mirrored : delta;
    }

    private void Advance(ref StateClock clock, PlanLayer layer, in AnimationParameters parameters, float dt)
    {
        clock.Previous = clock.Time;
        if (clock.State < 0 || dt == 0) return;
        var state = layer.States[clock.State];
        var speed = state.Speed * (state.SpeedParameter is { } sp ? parameters.GetFloat(sp) : 1f);
        if (speed == 0 || !float.IsFinite(speed)) return;
        var length = Length(state.Motion, parameters);
        clock.Time += (double)dt * speed / length;
        if (!state.Loop) clock.Time = Math.Clamp(clock.Time, 0d, 1d);
    }

    /// <summary>A motion's length in seconds (<see cref="FallbackLength"/> when it has none).</summary>
    private float Length(GraphMotion motion, in AnimationParameters parameters)
    {
        var length = MotionLength(motion, parameters);
        return length > 1e-6f ? length : FallbackLength;
    }

    private GraphPlan _plan = null!;

    /// <summary>A motion's length in seconds: a clip's duration, a tree's weighted average of its children's.</summary>
    private float MotionLength(GraphMotion motion, in AnimationParameters parameters)
    {
        if (motion.Clip >= 0) return motion.Clip < _plan.Clips.Count ? _plan.Clips.Duration(motion.Clip) : 0f;
        if (motion.Tree < 0) return 0f;
        var tree = _plan.Trees[motion.Tree];
        var n = tree.Children.Length;
        var start = PushWeights(tree, parameters);
        var length = 0f;
        for (var c = 0; c < n; c++)
        {
            var w = _weights[start + c];
            if (w <= MinWeight) continue;
            var child = tree.Children[c];
            var speed = MathF.Abs(child.Speed);
            var childLength = MotionLength(child.Motion, parameters);
            length += w * (speed > 1e-6f ? childLength / speed : childLength);
        }
        PopWeights(n);
        return length;
    }

    /// <summary>The clip with the largest share of a motion (through nested trees), or -1.</summary>
    internal int DominantClip(GraphPlan plan, GraphMotion motion, in AnimationParameters parameters)
    {
        _plan = plan;
        var best = -1;
        var bestWeight = 0f;
        Visit(motion, 1f, parameters);
        return best;

        void Visit(GraphMotion m, float weight, in AnimationParameters p)
        {
            if (m.Clip >= 0)
            {
                if (weight > bestWeight) (best, bestWeight) = (m.Clip, weight);
                return;
            }
            if (m.Tree < 0) return;
            var tree = _plan.Trees[m.Tree];
            var n = tree.Children.Length;
            var start = PushWeights(tree, p);
            for (var c = 0; c < n; c++)
                if (_weights[start + c] > MinWeight) Visit(tree.Children[c].Motion, weight * _weights[start + c], p);
            PopWeights(n);
        }
    }

    private PlanTransition? Choose(GraphState graph, LayerRuntime runtime, PlanLayer layer, in AnimationParameters parameters)
    {
        if (!runtime.InTransition)
        {
            return Try(graph, layer.Any, runtime, layer, runtime.Current, parameters)
                   ?? (runtime.Current.State >= 0 ? Try(graph, layer.States[runtime.Current.State].Out, runtime, layer, runtime.Current, parameters) : null);
        }
        var rule = runtime.Active?.Interruption ?? AnimationInterruption.None;
        if (rule == AnimationInterruption.None) return null;
        if (Try(graph, layer.Any, runtime, layer, runtime.Next, parameters) is { } any) return any;
        var fromCurrent = runtime.SourceState >= 0 && !runtime.Frozen ? layer.States[runtime.SourceState].Out : null;
        var fromNext = layer.States[runtime.Next.State].Out;
        return rule switch
        {
            AnimationInterruption.Current => fromCurrent != null ? Try(graph, fromCurrent, runtime, layer, runtime.Current, parameters) : null,
            AnimationInterruption.Next => Try(graph, fromNext, runtime, layer, runtime.Next, parameters),
            AnimationInterruption.CurrentThenNext =>
                (fromCurrent != null ? Try(graph, fromCurrent, runtime, layer, runtime.Current, parameters) : null)
                ?? Try(graph, fromNext, runtime, layer, runtime.Next, parameters),
            _ => Try(graph, fromNext, runtime, layer, runtime.Next, parameters)
                 ?? (fromCurrent != null ? Try(graph, fromCurrent, runtime, layer, runtime.Current, parameters) : null),
        };
    }

    private static PlanTransition? Try(GraphState graph, PlanTransition[] list, LayerRuntime runtime, PlanLayer layer, in StateClock clock,
        in AnimationParameters parameters)
    {
        foreach (var t in list)
        {
            // Don't re-enter what is already playing (or about to), unless allowed (state transitions to themselves are).
            if (t.From < 0 && !t.ToSelf && (t.To == runtime.Next.State || !runtime.InTransition && !runtime.Frozen && t.To == runtime.Current.State)) continue;
            if (runtime.InTransition && t.To == runtime.Next.State && !t.ToSelf) continue;
            if (t.ExitTime is { } exit)
            {
                if (clock.State < 0) continue;
                if (!ExitReached(clock.Previous, clock.Time, exit, layer.States[clock.State].Loop)) continue;
            }
            if (Holds(graph, t, parameters)) return t;
        }
        return null;
    }

    /// <summary>
    /// Whether an exit time opened this step: on a looping state with an exit time below 1, when the time crossed
    /// <c>n + exit</c> for some pass n in [previous, time); otherwise once the time reached it.
    /// </summary>
    internal static bool ExitReached(double previous, double time, float exit, bool loop)
    {
        if (loop && exit < 1f)
        {
            if (!(time > previous)) return false;
            var n = Math.Ceiling(previous - exit);
            if (n < 0) n = 0;
            return n + exit >= previous && n + exit < time;
        }
        return time >= exit;
    }

    private static bool Holds(GraphState graph, PlanTransition t, in AnimationParameters parameters)
    {
        foreach (var c in t.Conditions)
            if (!Holds(graph, c, parameters)) return false;
        // Taken: consume the triggers it tested.
        foreach (var c in t.Conditions)
        {
            if (c.Op != AnimationConditionOp.True) continue;
            var slot = parameters.Find(c.Parameter);
            if (slot >= 0 && parameters.Slot(slot).Type == AnimationParameterType.Trigger) graph.Consumed[slot] = parameters.Slot(slot).Int;
        }
        return true;
    }

    internal static bool Holds(GraphState graph, in PlanCondition c, in AnimationParameters parameters)
    {
        var slot = parameters.Find(c.Parameter);
        if (slot < 0) return c.Op == AnimationConditionOp.False;
        ref readonly var p = ref parameters.Slot(slot);
        if (p.Type == AnimationParameterType.Trigger)
        {
            var pending = graph.Pending(parameters, slot);
            return c.Op switch
            {
                AnimationConditionOp.True => pending,
                AnimationConditionOp.False => !pending,
                _ => Compare(c, pending ? 1f : 0f),
            };
        }
        return Compare(c, p.Number);
    }

    private static bool Compare(in PlanCondition c, float value) => c.Op switch
    {
        AnimationConditionOp.True => value != 0f,
        AnimationConditionOp.False => value == 0f,
        AnimationConditionOp.Greater => value > c.Value,
        AnimationConditionOp.Less => value < c.Value,
        AnimationConditionOp.Equal => value == c.Value,
        AnimationConditionOp.NotEqual => value != c.Value,
        _ => false,
    };

    private static void Start(LayerRuntime runtime, PlanTransition t)
    {
        var target = StateClock.At(t.To, t.Offset);
        if (t.Duration <= 0f)
        {
            runtime.Current = target;
            runtime.Next = StateClock.None;
            runtime.Frozen = false;
            runtime.Active = null;
            return;
        }
        if (runtime.InTransition || runtime.Frozen)
        {
            // Interrupted: fade from the pose it had reached.
            if (!runtime.HasLast)
            {
                runtime.Current = target;
                runtime.Next = StateClock.None;
                runtime.Frozen = false;
                runtime.Active = null;
                return;
            }
            runtime.Last.AsSpan().CopyTo(runtime.FrozenPose);
            runtime.Frozen = true;
            runtime.SourceState = -1;
        }
        else
        {
            runtime.SourceState = runtime.Current.State;
        }
        runtime.Next = target;
        runtime.Elapsed = 0f;
        runtime.Duration = t.Duration;
        runtime.Active = t;
    }

    private static void Finish(LayerRuntime runtime)
    {
        runtime.Current = runtime.Next;
        runtime.Next = StateClock.None;
        runtime.Frozen = false;
        runtime.Active = null;
        runtime.SourceState = -1;
    }

    /// <summary>
    /// Starts <paramref name="state"/> on a layer (an explicit play from code): crossfades over
    /// <paramref name="crossFade"/> seconds, or switches at once for 0.
    /// </summary>
    public static void Play(GraphState graph, int layer, int state, float crossFade, float normalizedTime)
    {
        var runtime = graph.Layers[layer];
        runtime.OneShot = false;
        var transition = new PlanTransition { To = state, Duration = Math.Max(crossFade, 0f), Offset = normalizedTime, Interruption = AnimationInterruption.None };
        Start(runtime, transition);
    }

    /// <summary>Plays <paramref name="state"/> once on a layer from its start, with the layer's weight following an envelope.</summary>
    public static void PlayOneShot(GraphState graph, int layer, int state, float fadeIn, float fadeOut)
    {
        Play(graph, layer, state, 0f, 0f);
        var runtime = graph.Layers[layer];
        runtime.OneShot = true;
        runtime.EnvelopeState = state;
        runtime.EnvelopeStart = 0d;
        runtime.EnvelopeElapsed = 0f;
        runtime.EnvelopeIn = float.IsFinite(fadeIn) ? Math.Max(fadeIn, 0f) : 0f;
        runtime.EnvelopeOut = float.IsFinite(fadeOut) ? Math.Max(fadeOut, 0f) : 0f;
    }

    // ---------------------------------------------------------------- weights

    /// <summary>Computes a tree's child weights onto the weight stack; returns where they start. Pop with <see cref="PopWeights"/>.</summary>
    private int PushWeights(PlanTree tree, in AnimationParameters parameters)
    {
        var n = tree.Children.Length;
        if (_weightTop + n > _weights.Length) Array.Resize(ref _weights, Math.Max(_weights.Length * 2, _weightTop + n));
        var start = _weightTop;
        _weightTop += n;
        Weights(tree, parameters, _weights.AsSpan(start, n));
        return start;
    }

    private void PopWeights(int n) => _weightTop -= n;

    internal static void Weights(PlanTree tree, in AnimationParameters parameters, Span<float> weights)
    {
        var x = tree.ParameterX is { } px ? parameters.GetFloat(px) : 0f;
        switch (tree.Kind)
        {
            case AnimationBlendTreeKind.Simple1D:
                BlendTreeMath.Weights1D(tree.Thresholds, x, weights);
                break;
            case AnimationBlendTreeKind.Directional2D:
                BlendTreeMath.WeightsDirectional(tree.Positions, new System.Numerics.Vector2(x, tree.ParameterY is { } dy ? parameters.GetFloat(dy) : 0f), weights);
                break;
            default:
                BlendTreeMath.WeightsCartesian(tree.Positions, new System.Numerics.Vector2(x, tree.ParameterY is { } cy ? parameters.GetFloat(cy) : 0f), weights);
                break;
        }
    }

    // ---------------------------------------------------------------- pose

    /// <summary>The skeleton a graph poses: names, parents, bind pose, mirror pairs.</summary>
    internal readonly ref struct Skeleton(ReadOnlySpan<int> parents, ReadOnlySpan<BonePose> bind, ReadOnlySpan<int> partners, PoseSetup? setup = null)
    {
        public readonly ReadOnlySpan<int> Parents = parents;
        public readonly ReadOnlySpan<BonePose> Bind = bind;
        public readonly ReadOnlySpan<int> Partners = partners;
        public readonly PoseSetup? Setup = setup;
    }

    /// <summary>
    /// The graph's pose this frame, in model space, into <paramref name="output"/>: the base layer, then each weighted
    /// layer overriding or adding on its masked bones (in parent-relative space). Records each layer's pose for
    /// interruptions. Allocates nothing once the pose pool is warm.
    /// </summary>
    public void Pose(GraphState graph, in AnimationParameters parameters, scoped in Skeleton skeleton, Span<BonePose> output)
    {
        var plan = graph.Plan!;
        _plan = plan;
        var pool = PoolFor(output.Length);
        if (graph.Layers.Length == 0)
        {
            skeleton.Bind.CopyTo(output);
            return;
        }
        Layer(graph, 0, parameters, skeleton, output, pool, reference: false);
        output.CopyTo(graph.Layers[0].Last);
        graph.Layers[0].HasLast = true;

        var blends = false;
        for (var l = 1; l < graph.Layers.Length; l++) blends |= plan.Layers[l].States.Length > 0 && graph.Layers[l].Weight > 0f;
        BonePose[]? local = null;
        if (blends)
        {
            local = pool.Rent(); // stays rented under the layers' scratch until the end
            PoseMath.ToLocal(output, skeleton.Parents, local);
        }
        for (var l = 1; l < graph.Layers.Length; l++)
        {
            var runtime = graph.Layers[l];
            if (plan.Layers[l].States.Length == 0) continue;
            var layerPose = pool.Rent();
            Layer(graph, l, parameters, skeleton, layerPose, pool, reference: false);
            layerPose.AsSpan().CopyTo(runtime.Last);
            runtime.HasLast = true;
            if (local != null && runtime.Weight > 0f)
            {
                var layerLocal = pool.Rent();
                PoseMath.ToLocal(layerPose, skeleton.Parents, layerLocal);
                var mask = runtime.Mask ?? ReadOnlySpan<float>.Empty;
                if (plan.Layers[l].Additive)
                {
                    var referencePose = pool.Rent();
                    Layer(graph, l, parameters, skeleton, referencePose, pool, reference: true);
                    var referenceLocal = pool.Rent();
                    PoseMath.ToLocal(referencePose, skeleton.Parents, referenceLocal);
                    PoseMath.Add(local, layerLocal, referenceLocal, runtime.Weight, mask);
                    pool.Return();
                    pool.Return();
                }
                else
                {
                    PoseMath.Override(local, layerLocal, runtime.Weight, mask);
                }
                pool.Return();
            }
            pool.Return();
        }
        if (local != null)
        {
            PoseMath.ToModel(local, skeleton.Parents, output);
            pool.Return();
        }
    }

    private void Layer(GraphState graph, int index, in AnimationParameters parameters, scoped in Skeleton skeleton, Span<BonePose> output, PosePool pool, bool reference)
    {
        var runtime = graph.Layers[index];
        var layer = graph.Plan!.Layers[index];
        if (!runtime.InTransition)
        {
            State(layer, runtime.Current, parameters, skeleton, output, pool, reference);
            return;
        }
        if (runtime.Frozen)
        {
            if (reference)
            {
                State(layer, runtime.Next, parameters, skeleton, output, pool, reference);
                return;
            }
            runtime.FrozenPose.AsSpan().CopyTo(output);
        }
        else
        {
            State(layer, runtime.Current, parameters, skeleton, output, pool, reference);
        }
        var next = pool.Rent();
        State(layer, runtime.Next, parameters, skeleton, next, pool, reference);
        PoseMath.BlendParentRelative(output, next, runtime.Progress, skeleton.Parents, pool);
        pool.Return();
    }

    private void State(PlanLayer layer, in StateClock clock, in AnimationParameters parameters, scoped in Skeleton skeleton, Span<BonePose> output,
        PosePool pool, bool reference)
    {
        if (clock.State < 0)
        {
            skeleton.Bind.CopyTo(output);
            return;
        }
        var state = layer.States[clock.State];
        Motion(state.Motion, clock.Time, state.Loop, parameters, skeleton, output, pool, reference, state.RootMotion);
    }

    private void Motion(GraphMotion motion, double time, bool loop, in AnimationParameters parameters, scoped in Skeleton skeleton,
        Span<BonePose> output, PosePool pool, bool reference, bool root)
    {
        var clips = _plan.Clips;
        if (motion.Clip >= 0 && motion.Clip < clips.Count)
        {
            var duration = clips.Duration(motion.Clip);
            var seconds = reference ? 0f : ClipSeconds(time, duration, loop);
            if (!ClipSampling.Sample(clips, motion.Clip, seconds, output, skeleton.Setup)) skeleton.Bind.CopyTo(output);
            else if (root && skeleton.Setup is { RootBone: >= 0 } setup) ClipSampling.Strip(output, clips, motion.Clip, setup);
        }
        else if (motion.Tree >= 0)
        {
            var tree = _plan.Trees[motion.Tree];
            var n = tree.Children.Length;
            var start = PushWeights(tree, parameters);
            var total = 0f;
            BonePose[]? blended = null; // the running blend, parent-relative, once a second child joins in
            for (var c = 0; c < n; c++)
            {
                var w = _weights[start + c];
                if (w <= MinWeight) continue;
                if (total == 0f)
                {
                    Motion(tree.Children[c].Motion, time, loop, parameters, skeleton, output, pool, reference, root);
                    total = w;
                    continue;
                }
                if (blended == null)
                {
                    blended = pool.Rent();
                    PoseMath.ToLocal(output, skeleton.Parents, blended);
                }
                var child = pool.Rent();
                Motion(tree.Children[c].Motion, time, loop, parameters, skeleton, child, pool, reference, root);
                var childLocal = pool.Rent();
                PoseMath.ToLocal(child, skeleton.Parents, childLocal);
                total += w;
                SkinningMath.Blend(blended, childLocal, w / total);
                pool.Return();
                pool.Return();
            }
            PopWeights(n);
            if (blended != null)
            {
                PoseMath.ToModel(blended, skeleton.Parents, output);
                pool.Return();
            }
            if (total == 0f) skeleton.Bind.CopyTo(output);
        }
        else
        {
            skeleton.Bind.CopyTo(output);
            return;
        }
        if (motion.Mirror && !skeleton.Partners.IsEmpty)
        {
            var scratch = pool.Rent();
            PoseMath.Mirror(output, skeleton.Bind, skeleton.Partners, scratch);
            pool.Return();
        }
    }

    /// <summary>Seconds into a clip at a state's normalized time: wrapped on loops, clamped otherwise.</summary>
    internal static float ClipSeconds(double normalized, float duration, bool loop)
    {
        if (!(duration > 0)) return 0f;
        var t = loop ? normalized - Math.Floor(normalized) : Math.Clamp(normalized, 0d, 1d);
        return (float)(t * duration);
    }
}

/// <summary>Receives the events a graph's layers cross (implemented by <see cref="Animators"/>).</summary>
internal interface IGraphEventSink
{
    /// <summary>How many more events the current entity may fire this frame.</summary>
    int Budget { get; }

    /// <summary>
    /// Fires the events of clip <paramref name="clip"/> crossed between two normalized times of a state; returns how
    /// many fired (at most <paramref name="max"/>).
    /// </summary>
    int Fire(AnimationClipsAsset clips, int clip, double previous, double time, bool loop, int max);
}
