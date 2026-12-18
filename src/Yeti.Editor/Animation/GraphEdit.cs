using Yeti.Animation;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// The animation graph editor's edits, as plain functions on an <see cref="AnimationGraph"/> (no UI): the panel clones
/// the graph, applies one of these, and records the before/after pair as one undo step (<see cref="AnimationGraphDocument"/>).
/// Names stay consistent: renaming or deleting a state, layer or blend tree updates every reference to it.
/// </summary>
internal static class GraphEdit
{
    /// <summary>The <see cref="AnimationTransition.From"/> of an any-state transition.</summary>
    public const string AnyState = "*";

    /// <summary>Whether a transition's <c>From</c> means the any state.</summary>
    public static bool IsAny(string? from) => from is null or AnyState;

    // ---------------------------------------------------------------- copies

    /// <summary>A deep copy: no array is shared with <paramref name="graph"/>, so editing the copy never touches it.</summary>
    public static AnimationGraph Clone(AnimationGraph graph)
    {
        var copy = new AnimationGraph { Layers = Copy(graph.Layers), BlendTrees = Copy(graph.BlendTrees) };
        if (copy.Layers != null)
            for (var i = 0; i < copy.Layers.Length; i++)
            {
                ref var l = ref copy.Layers[i];
                l.MaskBones = Copy(l.MaskBones);
                l.MaskRoots = Copy(l.MaskRoots);
                l.States = Copy(l.States);
                l.Transitions = Copy(l.Transitions);
                if (l.Transitions != null)
                    for (var t = 0; t < l.Transitions.Length; t++) l.Transitions[t].Conditions = Copy(l.Transitions[t].Conditions);
            }
        if (copy.BlendTrees != null)
            for (var i = 0; i < copy.BlendTrees.Length; i++) copy.BlendTrees[i].Children = Copy(copy.BlendTrees[i].Children);
        return copy;
    }

    private static T[]? Copy<T>(T[]? array) => array == null ? null : (T[])array.Clone();

    private static T[] Append<T>(T[]? array, T item)
    {
        var n = array?.Length ?? 0;
        var result = new T[n + 1];
        if (n > 0) Array.Copy(array!, result, n);
        result[n] = item;
        return result;
    }

    private static T[] RemoveAt<T>(T[] array, int index)
    {
        var result = new T[array.Length - 1];
        Array.Copy(array, 0, result, 0, index);
        Array.Copy(array, index + 1, result, index, array.Length - index - 1);
        return result;
    }

    private static void Move<T>(T[] array, int from, int to)
    {
        if ((uint)from >= (uint)array.Length || (uint)to >= (uint)array.Length || from == to) return;
        var item = array[from];
        if (from < to) Array.Copy(array, from + 1, array, from, to - from);
        else Array.Copy(array, to, array, to + 1, from - to);
        array[to] = item;
    }

    // ---------------------------------------------------------------- names

    /// <summary><paramref name="name"/>, or with " 2", " 3"... appended until <paramref name="taken"/> is false.</summary>
    public static string Unique(string name, Func<string, bool> taken)
    {
        if (string.IsNullOrWhiteSpace(name)) name = "New";
        if (!taken(name)) return name;
        for (var i = 2; ; i++)
            if (!taken($"{name} {i}")) return $"{name} {i}";
    }

    /// <summary>The index of the state named <paramref name="name"/> in <paramref name="layer"/>, or -1.</summary>
    public static int FindState(in AnimationLayer layer, string? name)
    {
        if (name == null || layer.States == null) return -1;
        for (var i = 0; i < layer.States.Length; i++)
            if (string.Equals(layer.States[i].Name, name, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>The index of the blend tree named <paramref name="name"/>, or -1.</summary>
    public static int FindTree(AnimationGraph graph, string? name)
    {
        if (name == null || graph.BlendTrees == null) return -1;
        for (var i = 0; i < graph.BlendTrees.Length; i++)
            if (string.Equals(graph.BlendTrees[i].Name, name, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>The name a layer is keyed by in the layout sidecar: its name, or <c>#index</c> when it has none.</summary>
    public static string LayerKey(AnimationGraph graph, int layer) =>
        graph.Layers is { } layers && (uint)layer < (uint)layers.Length && !string.IsNullOrEmpty(layers[layer].Name) ? layers[layer].Name! : "#" + layer;

    // ---------------------------------------------------------------- layers

    /// <summary>Adds a layer (a uniquely named state machine with full weight); returns its index.</summary>
    public static int AddLayer(AnimationGraph graph, string name)
    {
        name = Unique(name, n => FindLayer(graph, n) >= 0);
        graph.Layers = Append(graph.Layers, new AnimationLayer { Name = name });
        return graph.Layers.Length - 1;
    }

    /// <summary>The index of the layer named <paramref name="name"/>, or -1.</summary>
    public static int FindLayer(AnimationGraph graph, string? name)
    {
        if (graph.Layers == null) return -1;
        for (var i = 0; i < graph.Layers.Length; i++)
            if (string.Equals(graph.Layers[i].Name, name, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>Removes layer <paramref name="index"/>, and its positions from <paramref name="layout"/> (re-keying unnamed layers after it).</summary>
    public static void RemoveLayer(AnimationGraph graph, int index, GraphLayout? layout = null)
    {
        if (graph.Layers == null || (uint)index >= (uint)graph.Layers.Length) return;
        var before = LayerKeys(graph);
        graph.Layers = RemoveAt(graph.Layers, index);
        if (layout == null) return;
        var from = new int[graph.Layers.Length];
        for (var i = 0; i < from.Length; i++) from[i] = i < index ? i : i + 1;
        layout.RemapLayers(before, from, LayerKeys(graph));
    }

    /// <summary>Moves a layer to another place in the stack (the first is the base layer); <paramref name="layout"/> follows.</summary>
    public static void MoveLayer(AnimationGraph graph, int from, int to, GraphLayout? layout = null)
    {
        if (graph.Layers == null || (uint)from >= (uint)graph.Layers.Length || (uint)to >= (uint)graph.Layers.Length) return;
        var before = LayerKeys(graph);
        Move(graph.Layers, from, to);
        if (layout == null) return;
        var order = new int[graph.Layers.Length];
        for (var i = 0; i < order.Length; i++) order[i] = i;
        Move(order, from, to); // order[i]: where the layer now at i was
        layout.RemapLayers(before, order, LayerKeys(graph));
    }

    private static string[] LayerKeys(AnimationGraph graph)
    {
        var keys = new string[graph.Layers?.Length ?? 0];
        for (var i = 0; i < keys.Length; i++) keys[i] = LayerKey(graph, i);
        return keys;
    }

    /// <summary>Renames a layer (unique among layers); false if the name is taken or empty.</summary>
    public static bool RenameLayer(AnimationGraph graph, int index, string name)
    {
        if (graph.Layers == null || (uint)index >= (uint)graph.Layers.Length || string.IsNullOrWhiteSpace(name)) return false;
        var other = FindLayer(graph, name);
        if (other >= 0 && other != index) return false;
        graph.Layers[index].Name = name;
        return true;
    }

    // ---------------------------------------------------------------- states

    /// <summary>
    /// Adds a state named after <paramref name="name"/> (made unique) that plays <paramref name="clip"/>; the first
    /// state of a layer becomes its entry. Returns the name used.
    /// </summary>
    public static string AddState(AnimationGraph graph, int layer, string name, string? clip = null, string? tree = null)
    {
        ref var l = ref graph.Layers![layer];
        var layerCopy = l;
        name = Unique(name, n => FindState(layerCopy, n) >= 0 || n == AnyState);
        l.States = Append(l.States, new AnimationState { Name = name, Clip = clip, Tree = tree });
        if (l.States.Length == 1 || FindState(l, l.Entry) < 0) l.Entry = name;
        return name;
    }

    /// <summary>Renames a state and every transition and entry that names it; false if the name is taken, empty or "*".</summary>
    public static bool RenameState(AnimationGraph graph, int layer, string oldName, string newName)
    {
        ref var l = ref graph.Layers![layer];
        var index = FindState(l, oldName);
        if (index < 0 || string.IsNullOrWhiteSpace(newName) || newName == AnyState) return false;
        if (newName == oldName) return true;
        if (FindState(l, newName) >= 0) return false;
        l.States![index].Name = newName;
        if (l.Entry == oldName) l.Entry = newName;
        if (l.Transitions != null)
            for (var t = 0; t < l.Transitions.Length; t++)
            {
                ref var tr = ref l.Transitions[t];
                if (tr.From == oldName) tr.From = newName;
                if (tr.To == oldName) tr.To = newName;
            }
        return true;
    }

    /// <summary>Removes a state and every transition to or from it; the entry moves to the first state left.</summary>
    public static void RemoveState(AnimationGraph graph, int layer, string name)
    {
        ref var l = ref graph.Layers![layer];
        var index = FindState(l, name);
        if (index < 0) return;
        l.States = RemoveAt(l.States!, index);
        if (l.Transitions != null)
        {
            var kept = new List<AnimationTransition>(l.Transitions.Length);
            foreach (var t in l.Transitions)
                if (t.From != name && t.To != name) kept.Add(t);
            l.Transitions = kept.ToArray();
        }
        if (l.Entry == name) l.Entry = l.States.Length > 0 ? l.States[0].Name : null;
    }

    /// <summary>Makes <paramref name="name"/> the state the layer starts in.</summary>
    public static void SetEntry(AnimationGraph graph, int layer, string name)
    {
        ref var l = ref graph.Layers![layer];
        if (FindState(l, name) >= 0) l.Entry = name;
    }

    /// <summary>The state the layer actually starts in: the entry if it names a state, else the first state, or null.</summary>
    public static string? EffectiveEntry(in AnimationLayer layer) =>
        FindState(layer, layer.Entry) >= 0 ? layer.Entry : layer.States is { Length: > 0 } s ? s[0].Name : null;

    // ---------------------------------------------------------------- transitions

    /// <summary>Adds a transition (0.2 s crossfade, no conditions) from <paramref name="from"/> ("*": any state); returns its index.</summary>
    public static int AddTransition(AnimationGraph graph, int layer, string from, string to)
    {
        ref var l = ref graph.Layers![layer];
        // Any-state transitions are checked first, so a new one goes after the existing any-state ones (file order).
        l.Transitions = Append(l.Transitions, new AnimationTransition { From = IsAny(from) ? AnyState : from, To = to });
        return l.Transitions.Length - 1;
    }

    /// <summary>Removes transition <paramref name="index"/>.</summary>
    public static void RemoveTransition(AnimationGraph graph, int layer, int index)
    {
        ref var l = ref graph.Layers![layer];
        if (l.Transitions != null && (uint)index < (uint)l.Transitions.Length) l.Transitions = RemoveAt(l.Transitions, index);
    }

    /// <summary>Moves a transition earlier or later in the layer's list (the order transitions are tried in); returns its new index.</summary>
    public static int MoveTransition(AnimationGraph graph, int layer, int index, int delta)
    {
        ref var l = ref graph.Layers![layer];
        if (l.Transitions == null) return index;
        var to = Math.Clamp(index + delta, 0, l.Transitions.Length - 1);
        Move(l.Transitions, index, to);
        return to;
    }

    // ---------------------------------------------------------------- conditions

    /// <summary>Adds a condition to transition <paramref name="transition"/>; returns its index.</summary>
    public static int AddCondition(AnimationGraph graph, int layer, int transition, AnimationCondition condition)
    {
        ref var t = ref graph.Layers![layer].Transitions![transition];
        t.Conditions = Append(t.Conditions, condition);
        return t.Conditions.Length - 1;
    }

    /// <summary>Replaces condition <paramref name="index"/> of a transition.</summary>
    public static void SetCondition(AnimationGraph graph, int layer, int transition, int index, AnimationCondition condition)
    {
        ref var t = ref graph.Layers![layer].Transitions![transition];
        if (t.Conditions != null && (uint)index < (uint)t.Conditions.Length) t.Conditions[index] = condition;
    }

    /// <summary>Removes condition <paramref name="index"/> of a transition.</summary>
    public static void RemoveCondition(AnimationGraph graph, int layer, int transition, int index)
    {
        ref var t = ref graph.Layers![layer].Transitions![transition];
        if (t.Conditions != null && (uint)index < (uint)t.Conditions.Length) t.Conditions = RemoveAt(t.Conditions, index);
    }

    /// <summary>Whether <paramref name="op"/> compares against <see cref="AnimationCondition.Value"/> (True and False don't).</summary>
    public static bool UsesValue(AnimationConditionOp op) => op is not (AnimationConditionOp.True or AnimationConditionOp.False);

    /// <summary>
    /// A condition for a parameter of type <paramref name="type"/> with a sensible default op: triggers and bools test
    /// True, numbers Greater than 0.
    /// </summary>
    public static AnimationCondition DefaultCondition(string parameter, AnimationParameterType type) =>
        new(parameter, type is AnimationParameterType.Float or AnimationParameterType.Int ? AnimationConditionOp.Greater : AnimationConditionOp.True);

    // ---------------------------------------------------------------- blend trees

    /// <summary>Adds a blend tree named after <paramref name="name"/> (made unique); returns the name used.</summary>
    public static string AddTree(AnimationGraph graph, string name, AnimationBlendTreeKind kind = AnimationBlendTreeKind.Simple1D)
    {
        name = Unique(name, n => FindTree(graph, n) >= 0);
        graph.BlendTrees = Append(graph.BlendTrees, new AnimationBlendTree { Name = name, Kind = kind, Children = [] });
        return name;
    }

    /// <summary>Renames a blend tree and every state and child that plays it; false if taken or empty.</summary>
    public static bool RenameTree(AnimationGraph graph, string oldName, string newName)
    {
        var index = FindTree(graph, oldName);
        if (index < 0 || string.IsNullOrWhiteSpace(newName)) return false;
        if (newName == oldName) return true;
        if (FindTree(graph, newName) >= 0) return false;
        graph.BlendTrees![index].Name = newName;
        ReplaceTreeRefs(graph, oldName, newName);
        return true;
    }

    /// <summary>Removes a blend tree; states that played it play nothing, and children that nested it are removed.</summary>
    public static void RemoveTree(AnimationGraph graph, string name)
    {
        var index = FindTree(graph, name);
        if (index < 0) return;
        graph.BlendTrees = RemoveAt(graph.BlendTrees!, index);
        ReplaceTreeRefs(graph, name, null);
    }

    private static void ReplaceTreeRefs(AnimationGraph graph, string name, string? with)
    {
        if (graph.Layers != null)
            foreach (ref var l in graph.Layers.AsSpan())
                if (l.States != null)
                    foreach (ref var s in l.States.AsSpan())
                        if (s.Tree == name) s.Tree = with;
        if (graph.BlendTrees == null) return;
        foreach (ref var t in graph.BlendTrees.AsSpan())
        {
            if (t.Children == null) continue;
            if (with != null)
            {
                foreach (ref var c in t.Children.AsSpan())
                    if (c.Tree == name) c.Tree = with;
                continue;
            }
            var kept = new List<AnimationBlendChild>(t.Children.Length);
            foreach (var c in t.Children)
                if (c.Tree != name) kept.Add(c);
            t.Children = kept.ToArray();
        }
    }

    /// <summary>Adds a child to blend tree <paramref name="tree"/> (after the last, one step further along); returns its index.</summary>
    public static int AddChild(AnimationGraph graph, int tree, string? clip)
    {
        ref var t = ref graph.BlendTrees![tree];
        var child = new AnimationBlendChild { Clip = clip };
        if (t.Children is { Length: > 0 } c)
        {
            child.Threshold = c[^1].Threshold + 1f;
            child.Position = c.Length < Ring.Length ? Ring[c.Length] : c[^1].Position + new System.Numerics.Vector2(1, 0);
        }
        t.Children = Append(t.Children, child);
        return t.Children.Length - 1;
    }

    // Default 2D positions: the origin (idle), then around it.
    private static readonly System.Numerics.Vector2[] Ring =
        [new(0, 0), new(0, 1), new(1, 0), new(0, -1), new(-1, 0), new(1, 1), new(-1, 1), new(1, -1), new(-1, -1)];

    /// <summary>Removes child <paramref name="index"/> of blend tree <paramref name="tree"/>.</summary>
    public static void RemoveChild(AnimationGraph graph, int tree, int index)
    {
        ref var t = ref graph.BlendTrees![tree];
        if (t.Children != null && (uint)index < (uint)t.Children.Length) t.Children = RemoveAt(t.Children, index);
    }

    // ---------------------------------------------------------------- parameters

    /// <summary>
    /// Every parameter name the graph uses (conditions, trees, layer weights, state speeds) plus those in
    /// <paramref name="parameters"/>, sorted, without duplicates, into <paramref name="into"/> (cleared first).
    /// </summary>
    public static void CollectParameterNames(AnimationGraph? graph, in AnimationParameters parameters, List<string> into)
    {
        into.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? n)
        {
            if (!string.IsNullOrEmpty(n) && seen.Add(n)) into.Add(n);
        }
        for (var i = 0; i < AnimationParameters.Capacity; i++)
        {
            var p = parameters.Slot(i);
            if (p.Type != AnimationParameterType.None) Add(p.Name);
        }
        if (graph?.Layers != null)
            foreach (var l in graph.Layers)
            {
                Add(l.WeightParameter);
                if (l.States != null) foreach (var s in l.States) Add(s.SpeedParameter);
                if (l.Transitions != null)
                    foreach (var t in l.Transitions)
                        if (t.Conditions != null) foreach (var c in t.Conditions) Add(c.Parameter);
            }
        if (graph?.BlendTrees != null)
            foreach (var t in graph.BlendTrees)
            {
                Add(t.ParameterX);
                Add(t.ParameterY);
            }
        into.Sort(StringComparer.Ordinal);
    }
}
