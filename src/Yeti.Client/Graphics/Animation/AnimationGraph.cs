using System.Numerics;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Graphics;

/// <summary>
/// An animation graph: layers of state machines whose states play clips or blend trees, driven by an entity's
/// <see cref="AnimationParameters"/>. A data asset stored as <c>&lt;name&gt;.animgraph.data.json</c>, loaded through
/// <see cref="DataAssets"/> (cached, hot-reloaded) and played by an <see cref="AnimationGraphPlayer"/> next to an
/// <see cref="Animator"/>, whose clips (<see cref="Animator.Animations"/>) the graph names. Client only.
/// </summary>
/// <remarks>
/// <code>
/// {
///   "type": "yeti.animation-graph",
///   "version": 1,
///   "data": {
///     "Layers": [ { "Name": "Base", "Entry": "Locomotion",
///       "States": [ { "Name": "Locomotion", "Tree": "Move" }, { "Name": "Jump", "Clip": "Robot_Jump", "Loop": false } ],
///       "Transitions": [
///         { "From": "*", "To": "Jump", "Conditions": [ { "Parameter": "jump", "Op": "True" } ], "Duration": 0.1 },
///         { "From": "Jump", "To": "Locomotion", "ExitTime": 0.9, "Duration": 0.25 } ] } ],
///     "BlendTrees": [ { "Name": "Move", "Kind": "Simple1D", "ParameterX": "speed", "Children": [
///       { "Clip": "Robot_Idle", "Threshold": 0 }, { "Clip": "Robot_Walking", "Threshold": 2 }, { "Clip": "Robot_Running", "Threshold": 6 } ] } ]
///   }
/// }
/// </code>
/// <para>Names (states, trees, clips, layers) are matched exactly first, then ignoring case for clips. Problems (an
/// unknown clip, state or tree) are logged once when the graph is compiled; the rest of the graph still plays.</para>
/// </remarks>
[DataAsset, SceneName("yeti.animation-graph")]
public sealed class AnimationGraph
{
    /// <summary>The conventional file suffix: <c>.animgraph.data.json</c>.</summary>
    public const string Suffix = ".animgraph.data.json";

    /// <summary>
    /// The layers, bottom first. The first is the base layer: it always has full weight and no mask. Each later layer
    /// overrides or adds to the layers below it, on the bones of its mask, by its weight.
    /// </summary>
    public AnimationLayer[]? Layers;

    /// <summary>Blend trees, referenced by name from states (<see cref="AnimationState.Tree"/>) and from other trees.</summary>
    public AnimationBlendTree[]? BlendTrees;
}

/// <summary>How a layer combines with the layers below it.</summary>
public enum AnimationLayerBlend
{
    /// <summary>Replaces the pose below, blended by the layer's weight (e.g. an upper-body aim over locomotion).</summary>
    Override,

    /// <summary>
    /// Adds its clips' motion relative to each clip's first keyframe on top of the pose below, scaled by the layer's
    /// weight (e.g. breathing or a hit flinch).
    /// </summary>
    Additive,
}

/// <summary>One layer of an <see cref="AnimationGraph"/>: a state machine with a weight and a bone mask.</summary>
public struct AnimationLayer
{
    /// <summary>The layer's name (for <see cref="Animators.FindLayer"/>).</summary>
    public string? Name;

    /// <summary>The layer's weight, 0..1. Default 1. Ignored on the base layer.</summary>
    [Range(0, 1)]
    public float Weight;

    /// <summary>A float parameter multiplied into <see cref="Weight"/> (clamped to 0..1), so gameplay can fade the layer. Optional.</summary>
    public string? WeightParameter;

    /// <summary>Override (the default) or additive.</summary>
    public AnimationLayerBlend Blend;

    /// <summary>
    /// The bones this layer affects, by name. With <see cref="MaskRoots"/>, the union; with neither, every bone.
    /// Ignored on the base layer.
    /// </summary>
    public string[]? MaskBones;

    /// <summary>Bones that this layer affects together with everything below them (e.g. <c>"Spine"</c> for the upper body).</summary>
    public string[]? MaskRoots;

    /// <summary>The state the layer starts in; null or unknown: the first state.</summary>
    public string? Entry;

    /// <summary>The layer's states, each a clip or blend tree with its transitions.</summary>
    public AnimationState[]? States;

    /// <summary>The transitions between states, checked in order (any-state transitions first).</summary>
    public AnimationTransition[]? Transitions;

    /// <summary>A layer with full weight.</summary>
    public AnimationLayer() => Weight = 1f;
}

/// <summary>One state of a layer: plays a clip or a blend tree.</summary>
public struct AnimationState
{
    /// <summary>The state's name, unique within its layer.</summary>
    public string? Name;

    /// <summary>The clip to play (a name from the <see cref="Animator.Animations"/>). Ignored when <see cref="Tree"/> is set.</summary>
    public string? Clip;

    /// <summary>The blend tree to play, by <see cref="AnimationBlendTree.Name"/>.</summary>
    public string? Tree;

    /// <summary>Playback speed; default 1. Negative plays backwards.</summary>
    public float Speed;

    /// <summary>A parameter multiplied into <see cref="Speed"/> (e.g. a run-speed scale). Optional.</summary>
    public string? SpeedParameter;

    /// <summary>Whether the state loops (default true); otherwise it holds its last frame.</summary>
    public bool Loop;

    /// <summary>Plays the motion mirrored left to right (see <see cref="Animators"/>: bones are paired by name).</summary>
    public bool Mirror;

    /// <summary>
    /// Whether the state's root motion is taken out of the pose and handed to the entity's
    /// <see cref="Animation.RootMotion"/> (only when it has one). Only the base layer's motion moves the entity. Default false.
    /// </summary>
    public bool RootMotion;

    /// <summary>A state with speed 1 that loops.</summary>
    public AnimationState()
    {
        Speed = 1f;
        Loop = true;
    }
}

/// <summary>Which transitions may interrupt a running transition (see <see cref="AnimationTransition.Interruption"/>).</summary>
public enum AnimationInterruption
{
    /// <summary>Nothing interrupts it (the default), not even any-state transitions.</summary>
    None,

    /// <summary>Transitions from the state it leaves (and any-state transitions).</summary>
    Current,

    /// <summary>Transitions from the state it goes to (and any-state transitions).</summary>
    Next,

    /// <summary>Transitions from the state it leaves, then from the one it goes to (and any-state transitions).</summary>
    CurrentThenNext,

    /// <summary>Transitions from the state it goes to, then from the one it leaves (and any-state transitions).</summary>
    NextThenCurrent,
}

/// <summary>A transition between two states of a layer, taken when its conditions hold.</summary>
public struct AnimationTransition
{
    /// <summary>The state it leaves; <c>"*"</c> (or null) is the any state: it can be taken from every state.</summary>
    public string? From;

    /// <summary>The state it goes to.</summary>
    public string? To;

    /// <summary>All must hold (none: always true). A trigger condition consumes the trigger when the transition is taken.</summary>
    public AnimationCondition[]? Conditions;

    /// <summary>
    /// When set, the transition also waits for the leaving state's normalized time (0..1 is one pass of its motion).
    /// Below 1 on a looping state it opens once per loop, as the time crosses it; otherwise it opens once the time
    /// reaches it and stays open. Null: no exit time.
    /// </summary>
    public float? ExitTime;

    /// <summary>The crossfade, in seconds. Default 0.2; 0 switches at once.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float Duration;

    /// <summary>Where the state it goes to starts, as a normalized time. Default 0.</summary>
    public float Offset;

    /// <summary>What may interrupt this transition while it runs. Default <see cref="AnimationInterruption.None"/>.</summary>
    public AnimationInterruption Interruption;

    /// <summary>For an any-state transition: whether it may restart the state it goes to while that state plays. Default false.</summary>
    public bool CanTransitionToSelf;

    /// <summary>A transition with a 0.2 s crossfade.</summary>
    public AnimationTransition() => Duration = 0.2f;
}

/// <summary>How an <see cref="AnimationCondition"/> tests its parameter.</summary>
public enum AnimationConditionOp
{
    /// <summary>A bool is true, a number isn't 0, or a trigger is pending (and gets consumed).</summary>
    True,

    /// <summary>A bool is false, a number is 0, or a trigger isn't pending.</summary>
    False,

    /// <summary>The value is greater than <see cref="AnimationCondition.Value"/>.</summary>
    Greater,

    /// <summary>The value is less than <see cref="AnimationCondition.Value"/>.</summary>
    Less,

    /// <summary>The value equals <see cref="AnimationCondition.Value"/>.</summary>
    Equal,

    /// <summary>The value doesn't equal <see cref="AnimationCondition.Value"/>.</summary>
    NotEqual,
}

/// <summary>One test of a transition: a parameter against a value. A missing parameter fails every test but <see cref="AnimationConditionOp.False"/>.</summary>
public struct AnimationCondition
{
    /// <summary>The parameter's name in <see cref="AnimationParameters"/>.</summary>
    public string? Parameter;

    /// <summary>The test.</summary>
    public AnimationConditionOp Op;

    /// <summary>The value compared with (ints and bools compare as numbers).</summary>
    public float Value;

    /// <summary>Creates a condition.</summary>
    public AnimationCondition(string parameter, AnimationConditionOp op, float value = 0f)
    {
        Parameter = parameter;
        Op = op;
        Value = value;
    }
}

/// <summary>How a blend tree turns its parameters into child weights.</summary>
public enum AnimationBlendTreeKind
{
    /// <summary>One parameter (<see cref="AnimationBlendTree.ParameterX"/>) between children's thresholds, linearly.</summary>
    Simple1D,

    /// <summary>
    /// Two parameters as a direction and a speed (freeform directional: gradient bands in polar space). For movement
    /// clips laid out around the origin, with an idle at the origin.
    /// </summary>
    Directional2D,

    /// <summary>Two parameters as unrelated axes (freeform cartesian: gradient bands), e.g. lean and pitch.</summary>
    Cartesian2D,
}

/// <summary>
/// A blend tree: blends child motions (clips or other trees) by parameters. Children play in sync: they share one
/// normalized time, and the tree's length is the weighted average of theirs.
/// </summary>
public struct AnimationBlendTree
{
    /// <summary>The tree's name, referenced by states and other trees.</summary>
    public string? Name;

    /// <summary>1D, 2D directional or 2D cartesian.</summary>
    public AnimationBlendTreeKind Kind;

    /// <summary>The parameter on X (the only one for 1D).</summary>
    public string? ParameterX;

    /// <summary>The parameter on Y (2D).</summary>
    public string? ParameterY;

    /// <summary>The blended motions, each placed at its parameter value (1D) or position (2D).</summary>
    public AnimationBlendChild[]? Children;
}

/// <summary>One child of an <see cref="AnimationBlendTree"/>.</summary>
public struct AnimationBlendChild
{
    /// <summary>The clip, by name. Ignored when <see cref="Tree"/> is set.</summary>
    public string? Clip;

    /// <summary>A nested blend tree, by name (up to 8 deep).</summary>
    public string? Tree;

    /// <summary>Where it sits on a 1D tree's parameter.</summary>
    public float Threshold;

    /// <summary>Where it sits on a 2D tree's parameters.</summary>
    public Vector2 Position;

    /// <summary>Speed; default 1. Scales how much this child's length counts towards the tree's synced length.</summary>
    public float Speed;

    /// <summary>Plays this child mirrored left to right.</summary>
    public bool Mirror;

    /// <summary>A child with speed 1.</summary>
    public AnimationBlendChild() => Speed = 1f;
}

/// <summary>
/// Plays an <see cref="AnimationGraph"/> on an entity's <see cref="Animator"/>: the graph chooses and blends the clips
/// instead of <see cref="Animator.Clip"/>, reading the entity's <see cref="AnimationParameters"/>. Client only.
/// </summary>
/// <remarks>
/// <para>Put it next to an <see cref="Animator"/> (which supplies the clips, an overall <see cref="Animator.Speed"/> and
/// <see cref="Animator.Playing"/>) and a <see cref="ModelRenderer"/>. Removing it hands control back to the animator's
/// clip. The graph's runtime state (states, crossfades, consumed triggers) lives in <see cref="Animators"/>, read it with
/// <see cref="Animators.TryGetLayerState"/>; this component mirrors the base layer for convenience.</para>
/// </remarks>
[SceneName("yeti.animation-graph-player")]
public struct AnimationGraphPlayer : IComponent
{
    /// <summary>The graph, from <c>DataAssets.Load&lt;AnimationGraph&gt;</c>; saved in scenes as its path.</summary>
    public DataAsset<AnimationGraph> Graph;

    /// <summary>The base layer's current state (written each frame; not saved).</summary>
    [Transient] public string? State;

    /// <summary>The base layer's normalized time: 0..1 is one pass, a looping state keeps counting (not saved).</summary>
    [Transient] public float NormalizedTime;

    /// <summary>Plays <paramref name="graph"/>.</summary>
    public AnimationGraphPlayer(DataAsset<AnimationGraph> graph)
    {
        Graph = graph;
        State = null;
        NormalizedTime = 0f;
    }
}

/// <summary>A snapshot of one layer of an <see cref="AnimationGraphPlayer"/>, from <see cref="Animators.TryGetLayerState"/>.</summary>
public readonly struct AnimationLayerState
{
    internal AnimationLayerState(string? layer, string? state, float normalizedTime, string? next, float nextNormalizedTime, float progress, float weight)
    {
        Layer = layer;
        State = state;
        NormalizedTime = normalizedTime;
        NextState = next;
        NextNormalizedTime = nextNormalizedTime;
        TransitionProgress = progress;
        Weight = weight;
    }

    /// <summary>The layer's name.</summary>
    public string? Layer { get; }

    /// <summary>The state playing (the one being left, during a transition); null while an interrupted transition's frozen pose fades out.</summary>
    public string? State { get; }

    /// <summary>The state's normalized time: 0..1 is one pass; a looping state keeps counting (2.5 is halfway through its third pass).</summary>
    public float NormalizedTime { get; }

    /// <summary>The state being transitioned to, or null.</summary>
    public string? NextState { get; }

    /// <summary>The next state's normalized time.</summary>
    public float NextNormalizedTime { get; }

    /// <summary>How far the transition is, 0..1 (0 when there is none).</summary>
    public float TransitionProgress { get; }

    /// <summary>The layer's effective weight this frame (1 for the base layer).</summary>
    public float Weight { get; }

    /// <summary>Whether a transition is running.</summary>
    public bool InTransition => NextState != null;

    /// <inheritdoc />
    public override string ToString() =>
        NextState == null ? $"{Layer}: {State} @ {NormalizedTime:0.###}" : $"{Layer}: {State} -> {NextState} ({TransitionProgress:P0})";
}
