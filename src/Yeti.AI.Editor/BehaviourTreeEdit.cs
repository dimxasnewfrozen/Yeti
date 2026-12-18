namespace Yeti.AI.Editor;

/// <summary>
/// The Behaviour Tree panel's edits, as plain functions on a <see cref="BehaviourTree"/> (no UI): the panel clones the
/// tree, applies one of these, and records the before/after pair as one undo step (<see cref="BehaviourTreeDocument"/>).
/// References stay consistent: renaming or deleting a node or key updates the root, children, conditions and key
/// parameters that name it.
/// </summary>
internal static class BehaviourTreeEdit
{
    /// <summary>A deep copy: no array is shared with <paramref name="tree"/>.</summary>
    public static BehaviourTree Clone(BehaviourTree tree)
    {
        var copy = new BehaviourTree { Root = tree.Root, Keys = Copy(tree.Keys), Nodes = Copy(tree.Nodes) };
        if (copy.Nodes != null)
            for (var i = 0; i < copy.Nodes.Length; i++)
            {
                ref var n = ref copy.Nodes[i];
                n.Children = Copy(n.Children);
                n.Params = Copy(n.Params);
                n.Weights = Copy(n.Weights);
            }
        return copy;
    }

    /// <summary>A new tree that runs: a selector root with a one-second wait.</summary>
    public static BehaviourTree NewTree() => new()
    {
        Root = "root",
        Nodes = [new BtNode("root", BtNodeKind.Selector, "wait"), new BtNode("wait", BtNodeKind.Wait) { Seconds = 1 }],
    };

    private static T[]? Copy<T>(T[]? array) => array == null ? null : (T[])array.Clone();

    private static T[] Insert<T>(T[]? array, int index, T item)
    {
        var n = array?.Length ?? 0;
        index = index < 0 || index > n ? n : index;
        var result = new T[n + 1];
        if (n > 0)
        {
            Array.Copy(array!, 0, result, 0, index);
            Array.Copy(array!, index, result, index + 1, n - index);
        }
        result[index] = item;
        return result;
    }

    private static T[]? RemoveAt<T>(T[] array, int index)
    {
        if (array.Length == 1) return null;
        var result = new T[array.Length - 1];
        Array.Copy(array, 0, result, 0, index);
        Array.Copy(array, index + 1, result, index, array.Length - index - 1);
        return result;
    }

    // ---------------------------------------------------------------- nodes

    /// <summary><paramref name="name"/>, or with 2, 3... appended until no node has it.</summary>
    public static string UniqueId(BehaviourTree tree, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) name = "node";
        if (tree.FindNode(name) < 0) return name;
        for (var i = 2; ; i++)
            if (tree.FindNode(name + i) < 0) return name + i;
    }

    /// <summary>The default id for a new node of <paramref name="kind"/> (its name in camel case).</summary>
    public static string BaseId(BtNodeKind kind)
    {
        var s = kind.ToString();
        return char.ToLowerInvariant(s[0]) + s[1..];
    }

    /// <summary>
    /// Adds a node of <paramref name="kind"/> (with defaults its kind needs: a second for timed nodes) and returns its
    /// id. With a <paramref name="parent"/> it becomes that node's child at <paramref name="index"/> (-1: last), if it
    /// can; otherwise it is loose. The first node of an empty tree becomes the root.
    /// </summary>
    public static string AddNode(BehaviourTree tree, BtNodeKind kind, string? parent = null, int index = -1)
    {
        var id = UniqueId(tree, BaseId(kind));
        var node = new BtNode(id, kind);
        if (kind is BtNodeKind.Wait or BtNodeKind.Cooldown or BtNodeKind.TimeLimit) node.Seconds = 1f;
        if (kind == BtNodeKind.Action) node.Name = "MoveTo";
        tree.Nodes = Insert(tree.Nodes, -1, node);
        if (string.IsNullOrEmpty(tree.Root) || tree.FindNode(tree.Root) < 0) tree.Root = id;
        else if (parent != null) Connect(tree, parent, id, index);
        return id;
    }

    /// <summary>Deletes a node: it leaves its parent's children (and the root); its own children become loose nodes.</summary>
    public static bool DeleteNode(BehaviourTree tree, string id)
    {
        var i = tree.FindNode(id);
        if (i < 0) return false;
        Disconnect(tree, id);
        tree.Nodes = RemoveAt(tree.Nodes!, i);
        if (tree.Root == id) tree.Root = null;
        return true;
    }

    /// <summary>The id of the node whose children include <paramref name="id"/>, or null.</summary>
    public static string? ParentOf(BehaviourTree tree, string id)
    {
        foreach (var n in tree.Nodes ?? [])
            if (n.Children != null && Array.IndexOf(n.Children, id) >= 0) return n.Id;
        return null;
    }

    /// <summary>Whether <paramref name="ancestor"/> is <paramref name="id"/> or above it.</summary>
    public static bool IsAncestor(BehaviourTree tree, string ancestor, string id)
    {
        string? at = id;
        for (var guard = 0; at != null && guard < 10000; guard++, at = ParentOf(tree, at))
            if (at == ancestor) return true;
        return false;
    }

    /// <summary>Whether <paramref name="child"/> can become a child of <paramref name="parent"/>; <paramref name="reason"/> says why not.</summary>
    public static bool CanConnect(BehaviourTree tree, string parent, string child, out string reason)
    {
        reason = "";
        var p = tree.FindNode(parent);
        var c = tree.FindNode(child);
        if (p < 0 || c < 0) { reason = "No such node."; return false; }
        if (IsAncestor(tree, child, parent)) { reason = "That would make a cycle."; return false; }
        ref readonly var node = ref tree.Nodes![p];
        var count = node.Children?.Length ?? 0;
        if (node.Children != null && Array.IndexOf(node.Children, child) >= 0) count--;
        if (count >= BtNode.MaxChildren(node.Kind))
        {
            reason = BtNode.MaxChildren(node.Kind) == 0 ? $"A {node.Kind} has no children." : $"A {node.Kind} takes one child.";
            return false;
        }
        return true;
    }

    /// <summary>Makes <paramref name="child"/> a child of <paramref name="parent"/> at <paramref name="index"/> (-1: last), leaving its old parent (or the root); false if it can't.</summary>
    public static bool Connect(BehaviourTree tree, string parent, string child, int index = -1)
    {
        if (!CanConnect(tree, parent, child, out _)) return false;
        Disconnect(tree, child);
        if (tree.Root == child) tree.Root = null;
        ref var node = ref tree.Nodes![tree.FindNode(parent)];
        node.Children = Insert(node.Children, index, child);
        if (string.IsNullOrEmpty(tree.Root)) tree.Root = TopOf(tree, parent);
        return true;
    }

    private static string TopOf(BehaviourTree tree, string id)
    {
        var at = id;
        for (var guard = 0; guard < 10000 && ParentOf(tree, at) is { } p; guard++) at = p;
        return at;
    }

    /// <summary>Takes <paramref name="child"/> out of its parent's children (it becomes loose); false if it had no parent.</summary>
    public static bool Disconnect(BehaviourTree tree, string child)
    {
        var nodes = tree.Nodes ?? [];
        var found = false;
        for (var i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].Children is not { } ch) continue;
            var at = Array.IndexOf(ch, child);
            if (at < 0) continue;
            nodes[i].Children = RemoveAt(ch, at);
            found = true;
        }
        return found;
    }

    /// <summary>Moves a child of <paramref name="parent"/> from one position to another (priority order).</summary>
    public static bool MoveChild(BehaviourTree tree, string parent, int from, int to)
    {
        var p = tree.FindNode(parent);
        if (p < 0 || tree.Nodes![p].Children is not { } ch || (uint)from >= (uint)ch.Length || (uint)to >= (uint)ch.Length || from == to) return false;
        var item = ch[from];
        if (from < to) Array.Copy(ch, from + 1, ch, from, to - from);
        else Array.Copy(ch, to, ch, to + 1, from - to);
        ch[to] = item;
        return true;
    }

    /// <summary>Makes <paramref name="id"/> the root (leaving its parent).</summary>
    public static bool SetRoot(BehaviourTree tree, string id)
    {
        if (tree.FindNode(id) < 0) return false;
        Disconnect(tree, id);
        tree.Root = id;
        return true;
    }

    /// <summary>Renames a node and every reference to it; false if the new id is empty or taken.</summary>
    public static bool Rename(BehaviourTree tree, string id, string newId)
    {
        newId = newId.Trim();
        var i = tree.FindNode(id);
        if (i < 0 || string.IsNullOrEmpty(newId) || (newId != id && tree.FindNode(newId) >= 0)) return false;
        tree.Nodes![i].Id = newId;
        if (tree.Root == id) tree.Root = newId;
        foreach (ref var n in tree.Nodes.AsSpan())
            if (n.Children != null)
                for (var c = 0; c < n.Children.Length; c++)
                    if (n.Children[c] == id) n.Children[c] = newId;
        return true;
    }

    /// <summary>Changes a node's kind; children beyond what the new kind takes become loose.</summary>
    public static bool SetKind(BehaviourTree tree, string id, BtNodeKind kind)
    {
        var i = tree.FindNode(id);
        if (i < 0) return false;
        ref var n = ref tree.Nodes![i];
        n.Kind = kind;
        var max = BtNode.MaxChildren(kind);
        if (n.Children != null && n.Children.Length > max) n.Children = max == 0 ? null : n.Children[..max];
        if (kind is BtNodeKind.Wait or BtNodeKind.Cooldown or BtNodeKind.TimeLimit && n.Seconds <= 0) n.Seconds = 1f;
        if (!BtNode.IsCondition(kind)) n.Abort = BtAbort.None;
        return true;
    }

    /// <summary>Sets (or with a null value, removes) a parameter of an action or condition node.</summary>
    public static bool SetParam(BehaviourTree tree, string id, string name, string? value)
    {
        var i = tree.FindNode(id);
        if (i < 0) return false;
        ref var n = ref tree.Nodes![i];
        var ps = n.Params ?? [];
        for (var p = 0; p < ps.Length; p++)
        {
            if (ps[p].Name != name) continue;
            if (value == null) n.Params = RemoveAt(ps, p);
            else ps[p].Value = value;
            return true;
        }
        if (value != null) n.Params = Insert(n.Params, -1, new BtParam(name, value));
        return true;
    }

    /// <summary>A parameter's value text, or null when the node doesn't set it.</summary>
    public static string? GetParam(in BtNode node, string name)
    {
        foreach (var p in node.Params ?? [])
            if (p.Name == name) return p.Value;
        return null;
    }

    // ---------------------------------------------------------------- keys

    /// <summary>Adds a key with a unique name; returns the name.</summary>
    public static string AddKey(BehaviourTree tree, string name, BlackboardType type)
    {
        if (string.IsNullOrWhiteSpace(name)) name = "key";
        var unique = name;
        for (var i = 2; tree.FindKey(unique) >= 0; i++) unique = name + i;
        tree.Keys = Insert(tree.Keys, -1, new BlackboardKeyDef(unique, type));
        return unique;
    }

    /// <summary>Removes a key (nodes naming it then fail validation until fixed).</summary>
    public static bool RemoveKey(BehaviourTree tree, string name)
    {
        var i = tree.FindKey(name);
        if (i < 0) return false;
        tree.Keys = RemoveAt(tree.Keys!, i);
        return true;
    }

    /// <summary>
    /// Renames a key and every reference to it: conditions' and SetBlackboard's <see cref="BtNode.Key"/>, and parameters
    /// of key type (resolved through <paramref name="registry"/>). False if the new name is empty or taken.
    /// </summary>
    public static bool RenameKey(BehaviourTree tree, string name, string newName, BehaviourRegistry registry)
    {
        newName = newName.Trim();
        var k = tree.FindKey(name);
        if (k < 0 || string.IsNullOrEmpty(newName) || (newName != name && tree.FindKey(newName) >= 0)) return false;
        tree.Keys![k].Name = newName;
        foreach (ref var n in (tree.Nodes ?? []).AsSpan())
        {
            if (n.Key == name) n.Key = newName;
            if (n.Params == null || n.Kind is not (BtNodeKind.Action or BtNodeKind.Condition)) continue;
            var type = registry.Resolve(n.Kind == BtNodeKind.Action ? BehaviourKind.Action : BehaviourKind.Condition, n.Name);
            if (type == null) continue;
            var parameters = BehaviourRegistry.ParametersOf(type);
            for (var p = 0; p < n.Params.Length; p++)
                if (n.Params[p].Value == name && IsKeyParam(parameters, n.Params[p].Name)) n.Params[p].Value = newName;
        }
        return true;
    }

    private static bool IsKeyParam(IReadOnlyList<BehaviourParameter> parameters, string? name)
    {
        foreach (var p in parameters)
            if (p.Name == name) return p.IsKey;
        return false;
    }

    /// <summary>Replaces a key's definition (type, shared flag, default), keeping its name.</summary>
    public static bool SetKey(BehaviourTree tree, string name, BlackboardKeyDef def)
    {
        var k = tree.FindKey(name);
        if (k < 0) return false;
        def.Name = name;
        tree.Keys![k] = def;
        return true;
    }
}
