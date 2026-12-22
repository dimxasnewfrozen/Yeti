using System.Numerics;

namespace Yeti.Graphics;

/// <summary>A motion: a clip (index into the clip set), a blend tree (index into the plan's trees), or nothing.</summary>
internal readonly record struct GraphMotion(int Clip, int Tree, bool Mirror)
{
    public static readonly GraphMotion None = new(-1, -1, false);
}

/// <summary>A transition condition: a parameter compared with a value.</summary>
internal readonly record struct PlanCondition(string? Parameter, AnimationConditionOp Op, float Value);

/// <summary>A transition with its states as indices.</summary>
internal sealed class PlanTransition
{
    public int From = -1; // -1: any state
    public int To;
    public PlanCondition[] Conditions = [];
    public float? ExitTime;
    public float Duration;
    public float Offset;
    public AnimationInterruption Interruption;
    public bool ToSelf;
}

/// <summary>A state with its motion resolved and its outgoing transitions listed.</summary>
internal sealed class PlanState
{
    public string Name = "";
    public GraphMotion Motion = GraphMotion.None;
    public float Speed = 1f;
    public string? SpeedParameter;
    public bool Loop = true;
    public bool RootMotion;
    public PlanTransition[] Out = [];
}

/// <summary>A layer: its states, transitions, weight and bone mask.</summary>
internal sealed class PlanLayer
{
    public string Name = "";
    public float Weight = 1f;
    public string? WeightParameter;
    public bool Additive;
    public string[] MaskBones = [];
    public string[] MaskRoots = [];
    public int Entry;
    public PlanState[] States = [];
    public PlanTransition[] Any = [];

    public int FindState(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        for (var i = 0; i < States.Length; i++)
            if (string.Equals(States[i].Name, name, StringComparison.Ordinal)) return i;
        for (var i = 0; i < States.Length; i++)
            if (string.Equals(States[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}

/// <summary>One motion of a blend tree and where it sits: on the 1D axis or in the 2D plane.</summary>
internal readonly record struct PlanChild(GraphMotion Motion, float Threshold, Vector2 Position, float Speed);

/// <summary>A blend tree with its children's motions resolved.</summary>
internal sealed class PlanTree
{
    public string Name = "";
    public AnimationBlendTreeKind Kind;
    public string? ParameterX, ParameterY;
    public PlanChild[] Children = [];
    public float[] Thresholds = [];
    public Vector2[] Positions = [];
}

/// <summary>
/// An <see cref="AnimationGraph"/> compiled against one clip set: names resolved to indices, invalid references
/// reported in <see cref="Problems"/> and dropped. Immutable once built; shared by every entity playing the same graph
/// with the same clips, and rebuilt when either reloads.
/// </summary>
internal sealed class GraphPlan
{
    /// <summary>The deepest nesting of blend trees followed; deeper (or cyclic) references play nothing.</summary>
    public const int MaxTreeDepth = 8;

    public AnimationGraph Source = null!;
    public AnimationClipsAsset Clips = null!;
    public PlanLayer[] Layers = [];
    public PlanTree[] Trees = [];
    public List<string> Problems = [];

    /// <summary>Whether a state or child plays mirrored (the skeleton then needs its left/right pairs).</summary>
    public bool UsesMirror;

    /// <summary>Resolves a graph's names and clip handles to indices, sanitises its numbers and collects its mistakes in <see cref="Problems"/>; a graph with mistakes still compiles and plays what it can.</summary>
    public static GraphPlan Compile(AnimationGraph graph, AnimationClipsAsset clips)
    {
        var plan = new GraphPlan { Source = graph, Clips = clips };
        var trees = graph.BlendTrees ?? [];
        plan.Trees = new PlanTree[trees.Length];
        for (var i = 0; i < trees.Length; i++) plan.Trees[i] = new PlanTree { Name = trees[i].Name ?? "" };
        for (var i = 0; i < trees.Length; i++)
        {
            ref readonly var def = ref trees[i];
            var tree = plan.Trees[i];
            tree.Kind = def.Kind;
            tree.ParameterX = def.ParameterX;
            tree.ParameterY = def.ParameterY;
            var children = def.Children ?? [];
            tree.Children = new PlanChild[children.Length];
            tree.Thresholds = new float[children.Length];
            tree.Positions = new Vector2[children.Length];
            for (var c = 0; c < children.Length; c++)
            {
                ref readonly var child = ref children[c];
                var motion = plan.Motion(child.Clip, child.Tree, child.Mirror, $"blend tree '{tree.Name}' child {c}");
                tree.Children[c] = new PlanChild(motion, child.Threshold, child.Position, child.Speed);
                tree.Thresholds[c] = child.Threshold;
                tree.Positions[c] = child.Position;
            }
            if (string.IsNullOrEmpty(def.ParameterX)) plan.Problems.Add($"blend tree '{tree.Name}' has no ParameterX.");
            if (def.Kind != AnimationBlendTreeKind.Simple1D && string.IsNullOrEmpty(def.ParameterY))
                plan.Problems.Add($"2D blend tree '{tree.Name}' has no ParameterY.");
        }
        plan.BreakCycles();

        var layers = graph.Layers ?? [];
        plan.Layers = new PlanLayer[layers.Length];
        for (var l = 0; l < layers.Length; l++)
        {
            ref readonly var def = ref layers[l];
            var layer = new PlanLayer
            {
                Name = def.Name ?? $"Layer {l}",
                Weight = float.IsFinite(def.Weight) ? Math.Clamp(def.Weight, 0f, 1f) : 1f,
                WeightParameter = def.WeightParameter,
                Additive = def.Blend == AnimationLayerBlend.Additive,
                MaskBones = def.MaskBones ?? [],
                MaskRoots = def.MaskRoots ?? [],
            };
            var states = def.States ?? [];
            layer.States = new PlanState[states.Length];
            for (var s = 0; s < states.Length; s++)
            {
                ref readonly var sd = ref states[s];
                var name = string.IsNullOrEmpty(sd.Name) ? $"State {s}" : sd.Name;
                layer.States[s] = new PlanState
                {
                    Name = name,
                    // A state with neither clip nor tree is allowed: it shows the bind pose (an additive layer's "nothing").
                    Motion = string.IsNullOrEmpty(sd.Clip) && string.IsNullOrEmpty(sd.Tree) ? GraphMotion.None
                        : plan.Motion(sd.Clip, sd.Tree, sd.Mirror, $"layer '{layer.Name}' state '{name}'"),
                    Speed = float.IsFinite(sd.Speed) ? sd.Speed : 1f,
                    SpeedParameter = string.IsNullOrEmpty(sd.SpeedParameter) ? null : sd.SpeedParameter,
                    Loop = sd.Loop,
                    RootMotion = sd.RootMotion,
                };
            }
            if (states.Length == 0) plan.Problems.Add($"layer '{layer.Name}' has no states.");
            layer.Entry = layer.FindState(def.Entry);
            if (layer.Entry < 0)
            {
                if (!string.IsNullOrEmpty(def.Entry)) plan.Problems.Add($"layer '{layer.Name}': entry state '{def.Entry}' doesn't exist; starting in the first state.");
                layer.Entry = 0;
            }

            var any = new List<PlanTransition>();
            var outs = new List<PlanTransition>[states.Length];
            var transitions = def.Transitions ?? [];
            for (var t = 0; t < transitions.Length; t++)
            {
                ref readonly var td = ref transitions[t];
                var to = layer.FindState(td.To);
                if (to < 0)
                {
                    plan.Problems.Add($"layer '{layer.Name}' transition {t}: target state '{td.To}' doesn't exist; skipped.");
                    continue;
                }
                var isAny = string.IsNullOrEmpty(td.From) || td.From == "*";
                var from = isAny ? -1 : layer.FindState(td.From);
                if (!isAny && from < 0)
                {
                    plan.Problems.Add($"layer '{layer.Name}' transition {t}: source state '{td.From}' doesn't exist; skipped.");
                    continue;
                }
                var conditions = td.Conditions ?? [];
                var transition = new PlanTransition
                {
                    From = from, To = to,
                    Conditions = new PlanCondition[conditions.Length],
                    ExitTime = td.ExitTime is { } e && float.IsFinite(e) ? Math.Max(e, 0f) : null,
                    Duration = float.IsFinite(td.Duration) ? Math.Max(td.Duration, 0f) : 0f,
                    Offset = float.IsFinite(td.Offset) ? td.Offset : 0f,
                    Interruption = td.Interruption,
                    ToSelf = td.CanTransitionToSelf,
                };
                for (var c = 0; c < conditions.Length; c++)
                {
                    transition.Conditions[c] = new PlanCondition(conditions[c].Parameter, conditions[c].Op, conditions[c].Value);
                    if (string.IsNullOrEmpty(conditions[c].Parameter))
                        plan.Problems.Add($"layer '{layer.Name}' transition {t} condition {c} names no parameter; it never holds.");
                }
                if (isAny) any.Add(transition);
                else (outs[from] ??= []).Add(transition);
            }
            layer.Any = [.. any];
            for (var s = 0; s < states.Length; s++) layer.States[s].Out = outs[s]?.ToArray() ?? [];
            plan.Layers[l] = layer;
        }
        if (layers.Length == 0) plan.Problems.Add("the graph has no layers.");
        return plan;
    }

    private GraphMotion Motion(string? clip, string? tree, bool mirror, string where)
    {
        UsesMirror |= mirror;
        if (!string.IsNullOrEmpty(tree))
        {
            for (var i = 0; i < Trees.Length; i++)
                if (string.Equals(Trees[i].Name, tree, StringComparison.Ordinal)) return new GraphMotion(-1, i, mirror);
            Problems.Add($"{where}: blend tree '{tree}' doesn't exist; it plays nothing.");
            return GraphMotion.None;
        }
        if (string.IsNullOrEmpty(clip))
        {
            Problems.Add($"{where} names no clip or tree; it plays nothing.");
            return GraphMotion.None;
        }
        var index = Clips.Find(clip);
        if (index < 0) Problems.Add($"{where}: clip '{clip}' isn't in the animations; it plays nothing.");
        return index >= 0 ? new GraphMotion(index, -1, mirror) : GraphMotion.None;
    }

    /// <summary>Cuts references that make a tree contain itself, or nest deeper than <see cref="MaxTreeDepth"/>.</summary>
    private void BreakCycles()
    {
        var path = new List<int>();
        for (var i = 0; i < Trees.Length; i++) Visit(i);

        void Visit(int tree)
        {
            path.Add(tree);
            var children = Trees[tree].Children;
            for (var c = 0; c < children.Length; c++)
            {
                var child = children[c].Motion.Tree;
                if (child < 0) continue;
                if (path.Contains(child) || path.Count >= MaxTreeDepth)
                {
                    Problems.Add($"blend tree '{Trees[tree].Name}' child {c}: tree '{Trees[child].Name}' "
                                 + (path.Contains(child) ? "contains itself" : $"nests deeper than {MaxTreeDepth}") + "; it plays nothing.");
                    children[c] = children[c] with { Motion = GraphMotion.None };
                    continue;
                }
                Visit(child);
            }
            path.RemoveAt(path.Count - 1);
        }
    }
}

/// <summary>
/// Blend tree weights, pure: 1D between thresholds, and 2D gradient bands (freeform cartesian, and freeform directional
/// in polar space). Weights are written into a caller's span and sum to 1 (all 0 when there are no children).
/// </summary>
internal static class BlendTreeMath
{
    /// <summary>
    /// 1D: the two children whose thresholds bracket <paramref name="x"/> share the weight linearly; below the lowest or
    /// above the highest, that child alone. Children with equal thresholds split their share.
    /// </summary>
    public static void Weights1D(ReadOnlySpan<float> thresholds, float x, Span<float> weights)
    {
        weights.Clear();
        var n = thresholds.Length;
        if (n == 0) return;
        if (!float.IsFinite(x)) x = 0f;
        int lower = -1, upper = -1;
        for (var i = 0; i < n; i++)
        {
            var t = thresholds[i];
            if (t <= x && (lower < 0 || t > thresholds[lower])) lower = i;
            if (t >= x && (upper < 0 || t < thresholds[upper])) upper = i;
        }
        if (lower < 0) Share(thresholds, thresholds[upper], 1f, weights);
        else if (upper < 0) Share(thresholds, thresholds[lower], 1f, weights);
        else if (thresholds[lower] == thresholds[upper]) Share(thresholds, thresholds[lower], 1f, weights);
        else
        {
            var t = (x - thresholds[lower]) / (thresholds[upper] - thresholds[lower]);
            Share(thresholds, thresholds[lower], 1f - t, weights);
            Share(thresholds, thresholds[upper], t, weights);
        }
    }

    private static void Share(ReadOnlySpan<float> thresholds, float at, float weight, Span<float> weights)
    {
        var count = 0;
        for (var i = 0; i < thresholds.Length; i++)
            if (thresholds[i] == at) count++;
        for (var i = 0; i < thresholds.Length; i++)
            if (thresholds[i] == at) weights[i] += weight / count;
    }

    /// <summary>
    /// 2D freeform cartesian (gradient band interpolation): each child's influence is the smallest, over every other
    /// child, of how far <paramref name="p"/> is from that other child along the line between them; then normalized.
    /// At a child's position it gets everything.
    /// </summary>
    public static void WeightsCartesian(ReadOnlySpan<Vector2> points, Vector2 p, Span<float> weights)
    {
        var n = points.Length;
        weights.Clear();
        if (n == 0) return;
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) p = Vector2.Zero;
        if (n == 1)
        {
            weights[0] = 1f;
            return;
        }
        for (var i = 0; i < n; i++)
        {
            var h = 1f;
            for (var j = 0; j < n && h > 0f; j++)
            {
                if (j == i) continue;
                var ij = points[j] - points[i];
                var len2 = ij.LengthSquared();
                if (len2 <= 1e-12f) continue; // coincident children
                var value = 1f - Vector2.Dot(p - points[i], ij) / len2;
                h = Math.Min(h, value);
            }
            weights[i] = Math.Max(h, 0f);
        }
        Normalize(weights, points, p);
    }

    /// <summary>The angle weighting of directional bands: Unity's and Johansen's choice of 2.</summary>
    private const float AngleWeight = 2f;

    /// <summary>
    /// 2D freeform directional (gradient bands in polar space): like <see cref="WeightsCartesian"/>, but the distance
    /// between two children mixes their difference in magnitude (relative to their mean) with the angle between them,
    /// so blending between directions follows the circle rather than cutting across it. A child at the origin (idle)
    /// is measured along each direction.
    /// </summary>
    public static void WeightsDirectional(ReadOnlySpan<Vector2> points, Vector2 p, Span<float> weights)
    {
        var n = points.Length;
        weights.Clear();
        if (n == 0) return;
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) p = Vector2.Zero;
        if (n == 1)
        {
            weights[0] = 1f;
            return;
        }
        var pm = p.Length();
        for (var i = 0; i < n; i++)
        {
            var pi = points[i];
            var mi = pi.Length();
            var h = 1f;
            for (var j = 0; j < n && h > 0f; j++)
            {
                if (j == i) continue;
                var pj = points[j];
                var mj = pj.Length();
                var mean = (mi + mj) * 0.5f;
                if (mean <= 1e-6f) continue; // two children at the origin
                // Angles: measured from i; a child at the origin borrows the other's direction.
                float angleIJ, angleIP;
                if (mi <= 1e-6f)
                {
                    angleIJ = 0f;
                    angleIP = pm <= 1e-6f ? 0f : SignedAngle(pj, p);
                }
                else if (mj <= 1e-6f)
                {
                    angleIJ = 0f;
                    angleIP = pm <= 1e-6f ? 0f : SignedAngle(pi, p);
                }
                else
                {
                    angleIJ = SignedAngle(pi, pj);
                    angleIP = pm <= 1e-6f ? 0f : SignedAngle(pi, p);
                }
                var vij = new Vector2((mj - mi) / mean, angleIJ * AngleWeight);
                var vip = new Vector2((pm - mi) / mean, angleIP * AngleWeight);
                var len2 = vij.LengthSquared();
                if (len2 <= 1e-12f) continue;
                h = Math.Min(h, 1f - Vector2.Dot(vip, vij) / len2);
            }
            weights[i] = Math.Max(h, 0f);
        }
        Normalize(weights, points, p);
    }

    private static float SignedAngle(Vector2 from, Vector2 to) =>
        MathF.Atan2(from.X * to.Y - from.Y * to.X, Vector2.Dot(from, to));

    /// <summary>Scales the weights to sum to 1; if they are all 0 (outside every band), the nearest child takes it all.</summary>
    private static void Normalize(Span<float> weights, ReadOnlySpan<Vector2> points, Vector2 p)
    {
        var sum = 0f;
        foreach (var w in weights) sum += w;
        if (sum > 1e-6f)
        {
            for (var i = 0; i < weights.Length; i++) weights[i] /= sum;
            return;
        }
        var nearest = 0;
        for (var i = 1; i < points.Length; i++)
            if (Vector2.DistanceSquared(points[i], p) < Vector2.DistanceSquared(points[nearest], p)) nearest = i;
        weights.Clear();
        weights[nearest] = 1f;
    }
}
