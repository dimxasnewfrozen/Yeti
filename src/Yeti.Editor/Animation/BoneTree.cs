namespace Yeti.Editor;

/// <summary>How a layer mask names a bone (see <see cref="Graphics.AnimationLayer.MaskBones"/> and <c>MaskRoots</c>).</summary>
[Flags]
internal enum BoneMaskFlags
{
    /// <summary>Not named.</summary>
    None = 0,

    /// <summary>Named in <c>MaskBones</c>: the bone alone.</summary>
    Bone = 1,

    /// <summary>Named in <c>MaskRoots</c>: the bone and everything below it.</summary>
    Root = 2,
}

/// <summary>
/// A skeleton as a tree for the layer mask picker: bones in depth-first order with their depth, built from
/// <c>Animators.BoneName</c>/<c>BoneCount</c> and the bone parents, plus the mask rules the runtime applies.
/// </summary>
internal sealed class BoneTree
{
    private BoneTree(string[] names, int[] parents, int[] order, int[] depth)
    {
        Names = names;
        Parents = parents;
        Order = order;
        Depth = depth;
    }

    /// <summary>Bone names by bone index.</summary>
    public string[] Names { get; }

    /// <summary>Each bone's parent index (-1 for roots).</summary>
    public int[] Parents { get; }

    /// <summary>Bone indices in depth-first order (children after their parent, siblings in index order).</summary>
    public int[] Order { get; }

    /// <summary>Each bone's depth (roots are 0), by bone index.</summary>
    public int[] Depth { get; }

    /// <summary>The number of bones.</summary>
    public int Count => Names.Length;

    /// <summary>Builds the tree. A parent index that is out of range, or a cycle, makes the bone a root.</summary>
    public static BoneTree Build(string[] names, int[] parents)
    {
        var n = names.Length;
        var fixedParents = new int[n];
        for (var i = 0; i < n; i++)
        {
            var p = i < parents.Length ? parents[i] : -1;
            fixedParents[i] = (uint)p < (uint)n && p != i ? p : -1;
        }
        // Break cycles: walk up at most n steps.
        for (var i = 0; i < n; i++)
        {
            var p = fixedParents[i];
            for (var steps = 0; p >= 0 && steps <= n; steps++) p = fixedParents[p];
            if (p >= 0) fixedParents[i] = -1;
        }
        var children = new List<int>[n];
        for (var i = 0; i < n; i++) children[i] = [];
        var roots = new List<int>();
        for (var i = 0; i < n; i++)
            if (fixedParents[i] < 0) roots.Add(i);
            else children[fixedParents[i]].Add(i);
        var order = new List<int>(n);
        var depth = new int[n];
        var stack = new Stack<(int Bone, int Depth)>();
        for (var r = roots.Count - 1; r >= 0; r--) stack.Push((roots[r], 0));
        while (stack.Count > 0)
        {
            var (bone, d) = stack.Pop();
            order.Add(bone);
            depth[bone] = d;
            var c = children[bone];
            for (var k = c.Count - 1; k >= 0; k--) stack.Push((c[k], d + 1));
        }
        return new BoneTree(names, fixedParents, order.ToArray(), depth);
    }

    /// <summary>How the mask names <paramref name="bone"/> itself.</summary>
    public BoneMaskFlags Flags(int bone, string[]? maskBones, string[]? maskRoots)
    {
        var f = BoneMaskFlags.None;
        if (Contains(maskBones, Names[bone])) f |= BoneMaskFlags.Bone;
        if (Contains(maskRoots, Names[bone])) f |= BoneMaskFlags.Root;
        return f;
    }

    /// <summary>
    /// Whether the mask affects <paramref name="bone"/>: with no names at all, every bone; otherwise a bone named in
    /// <c>MaskBones</c>, or one at or below a bone named in <c>MaskRoots</c>.
    /// </summary>
    public bool Includes(int bone, string[]? maskBones, string[]? maskRoots)
    {
        if ((maskBones == null || maskBones.Length == 0) && (maskRoots == null || maskRoots.Length == 0)) return true;
        if (Contains(maskBones, Names[bone])) return true;
        for (var b = bone; b >= 0; b = Parents[b])
            if (Contains(maskRoots, Names[b])) return true;
        return false;
    }

    /// <summary>A copy of <paramref name="list"/> with <paramref name="name"/> added or removed; null when it ends up empty.</summary>
    public static string[]? Toggle(string[]? list, string name, bool on)
    {
        var items = list == null ? new List<string>() : new List<string>(list);
        items.RemoveAll(n => string.Equals(n, name, StringComparison.Ordinal));
        if (on) items.Add(name);
        return items.Count == 0 ? null : items.ToArray();
    }

    /// <summary>Names in <paramref name="list"/> that aren't bones of this skeleton (a mask for another model).</summary>
    public IEnumerable<string> Unknown(string[]? list)
    {
        if (list == null) yield break;
        foreach (var n in list)
            if (Array.IndexOf(Names, n) < 0) yield return n;
    }

    private static bool Contains(string[]? list, string name)
    {
        if (list == null) return false;
        foreach (var n in list)
            if (string.Equals(n, name, StringComparison.Ordinal)) return true;
        return false;
    }
}
