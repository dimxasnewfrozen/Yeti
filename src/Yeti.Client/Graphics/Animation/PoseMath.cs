using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// Pose operations for animation graphs and IK, pure (no raylib): converting model-space poses (what raylib's clips
/// hold) to parent-relative ones and back, layer blending with masks, additive layers, and left/right mirroring.
/// </summary>
/// <remarks>
/// Bones are assumed to come parents first (raylib's glTF loader requires it); a bone whose parent index isn't lower
/// than its own is treated as a root. Scale is carried per axis, which is exact for uniform scale.
/// </remarks>
internal static class PoseMath
{
    /// <summary>Parent-relative poses from model-space ones.</summary>
    public static void ToLocal(ReadOnlySpan<BonePose> model, ReadOnlySpan<int> parents, Span<BonePose> local)
    {
        var n = Math.Min(Math.Min(model.Length, local.Length), parents.Length);
        for (var i = 0; i < n; i++)
        {
            var p = parents[i];
            if (p < 0 || p >= i)
            {
                local[i] = model[i];
                continue;
            }
            ref readonly var parent = ref model[p];
            ref readonly var child = ref model[i];
            var inverse = Quaternion.Conjugate(Quaternion.Normalize(parent.Rotation));
            local[i] = new BonePose(
                Divide(Vector3.Transform(child.Translation - parent.Translation, inverse), parent.Scale),
                Quaternion.Normalize(inverse * child.Rotation),
                Divide(child.Scale, parent.Scale));
        }
    }

    /// <summary>Model-space poses from parent-relative ones (parents first).</summary>
    public static void ToModel(ReadOnlySpan<BonePose> local, ReadOnlySpan<int> parents, Span<BonePose> model)
    {
        var n = Math.Min(Math.Min(model.Length, local.Length), parents.Length);
        for (var i = 0; i < n; i++)
        {
            var p = parents[i];
            if (p < 0 || p >= i)
            {
                model[i] = local[i];
                continue;
            }
            var parent = model[p];
            ref readonly var child = ref local[i];
            model[i] = new BonePose(
                parent.Translation + Vector3.Transform(child.Translation * parent.Scale, parent.Rotation),
                Quaternion.Normalize(parent.Rotation * child.Rotation),
                parent.Scale * child.Scale);
        }
    }

    /// <summary>
    /// Blends <paramref name="pose"/> towards <paramref name="target"/> by <paramref name="t"/> (both model space; the
    /// result goes into <paramref name="pose"/>) in parent-relative space, so bones keep their lengths however far apart
    /// the rotations are (a model-space lerp of positions shortens limbs). Uses two poses from <paramref name="pool"/>.
    /// </summary>
    public static void BlendParentRelative(Span<BonePose> pose, ReadOnlySpan<BonePose> target, float t, ReadOnlySpan<int> parents, PosePool pool)
    {
        var a = pool.Rent();
        var b = pool.Rent();
        ToLocal(pose, parents, a);
        ToLocal(target, parents, b);
        SkinningMath.Blend(a, b, t);
        ToModel(a, parents, pose);
        pool.Return();
        pool.Return();
    }

    /// <summary>An override layer: each bone of <paramref name="pose"/> moves towards <paramref name="layer"/> by weight × mask.</summary>
    public static void Override(Span<BonePose> pose, ReadOnlySpan<BonePose> layer, float weight, ReadOnlySpan<float> mask)
    {
        var n = Math.Min(pose.Length, layer.Length);
        for (var i = 0; i < n; i++)
        {
            var w = weight * (mask.IsEmpty ? 1f : mask[i]);
            if (w > 0f) pose[i] = SkinningMath.Lerp(pose[i], layer[i], w);
        }
    }

    /// <summary>
    /// An additive layer, in parent-relative space: each bone of <paramref name="pose"/> gains the difference between
    /// <paramref name="layer"/> and its <paramref name="reference"/> pose, scaled by weight × mask.
    /// </summary>
    public static void Add(Span<BonePose> pose, ReadOnlySpan<BonePose> layer, ReadOnlySpan<BonePose> reference, float weight, ReadOnlySpan<float> mask)
    {
        var n = Math.Min(pose.Length, Math.Min(layer.Length, reference.Length));
        for (var i = 0; i < n; i++)
        {
            var w = weight * (mask.IsEmpty ? 1f : mask[i]);
            if (w <= 0f) continue;
            ref readonly var l = ref layer[i];
            ref readonly var r = ref reference[i];
            var delta = Quaternion.Normalize(Quaternion.Conjugate(r.Rotation) * l.Rotation);
            if (delta.W < 0) delta = -delta; // the short way
            ref var b = ref pose[i];
            b.Rotation = Quaternion.Normalize(b.Rotation * Quaternion.Slerp(Quaternion.Identity, delta, w));
            b.Translation += (l.Translation - r.Translation) * w;
            b.Scale *= Vector3.Lerp(Vector3.One, Divide(l.Scale, r.Scale), w);
        }
    }

    /// <summary>
    /// Mirrors a model-space pose left to right across the model's X = 0 plane: each bone takes its partner's motion
    /// (relative to the partner's bind pose), reflected, applied to its own bind pose. Assumes a rig whose bind pose and
    /// mesh are symmetric across X = 0; bones without a partner mirror themselves. <paramref name="scratch"/> is a copy buffer.
    /// </summary>
    public static void Mirror(Span<BonePose> pose, ReadOnlySpan<BonePose> bind, ReadOnlySpan<int> partners, Span<BonePose> scratch)
    {
        var n = Math.Min(Math.Min(pose.Length, bind.Length), Math.Min(partners.Length, scratch.Length));
        pose[..n].CopyTo(scratch);
        for (var b = 0; b < n; b++)
        {
            var p = (uint)partners[b] < (uint)n ? partners[b] : b;
            ref readonly var source = ref scratch[p];
            ref readonly var sourceBind = ref bind[p];
            ref readonly var ownBind = ref bind[b];
            // The partner's skin transform (bind -> posed), as a rotation and a translation...
            var rotation = Quaternion.Normalize(source.Rotation * Quaternion.Conjugate(sourceBind.Rotation));
            var translation = source.Translation - Vector3.Transform(sourceBind.Translation, rotation);
            // ...reflected across X (M R M for M = diag(-1, 1, 1))...
            var mirroredRotation = new Quaternion(rotation.X, -rotation.Y, -rotation.Z, rotation.W);
            var mirroredTranslation = new Vector3(-translation.X, translation.Y, translation.Z);
            // ...applied to this bone's bind pose.
            pose[b] = new BonePose(Vector3.Transform(ownBind.Translation, mirroredRotation) + mirroredTranslation,
                Quaternion.Normalize(mirroredRotation * ownBind.Rotation), source.Scale);
        }
    }

    /// <summary>Left/right bone pairs by name: <c>.L/.R</c>, <c>_L/_R</c>, <c>L_/R_</c> and <c>Left/Right</c> (any case style). Unpaired bones map to themselves.</summary>
    public static int[] MirrorPartners(ReadOnlySpan<string> names)
    {
        var partners = new int[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            partners[i] = i;
            if (Counterpart(names[i]) is not { } other) continue;
            for (var j = 0; j < names.Length; j++)
                if (j != i && string.Equals(names[j], other, StringComparison.Ordinal))
                {
                    partners[i] = j;
                    break;
                }
        }
        return partners;
    }

    private static readonly (string A, string B)[] Suffixes = [(".L", ".R"), ("_L", "_R"), (".l", ".r"), ("_l", "_r"), ("-L", "-R")];
    private static readonly (string A, string B)[] Prefixes = [("L_", "R_"), ("l_", "r_"), ("L.", "R.")];
    private static readonly (string A, string B)[] Words = [("Left", "Right"), ("left", "right"), ("LEFT", "RIGHT")];

    /// <summary>The name of a bone's left/right counterpart, or null.</summary>
    internal static string? Counterpart(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        foreach (var (a, b) in Suffixes)
        {
            if (name.EndsWith(a, StringComparison.Ordinal)) return name[..^a.Length] + b;
            if (name.EndsWith(b, StringComparison.Ordinal)) return name[..^b.Length] + a;
        }
        foreach (var (a, b) in Prefixes)
        {
            if (name.StartsWith(a, StringComparison.Ordinal)) return b + name[a.Length..];
            if (name.StartsWith(b, StringComparison.Ordinal)) return a + name[b.Length..];
        }
        foreach (var (a, b) in Words)
        {
            if (name.Contains(a, StringComparison.Ordinal)) return name.Replace(a, b, StringComparison.Ordinal);
            if (name.Contains(b, StringComparison.Ordinal)) return name.Replace(b, a, StringComparison.Ordinal);
        }
        return null;
    }

    /// <summary>
    /// A layer's per-bone weights: 1 on the named bones and on every bone under a named root, 0 elsewhere. Null (every
    /// bone) when neither list names anything. Unknown names are reported through <paramref name="unknown"/>.
    /// </summary>
    public static float[]? Mask(ReadOnlySpan<string> names, ReadOnlySpan<int> parents, string[] bones, string[] roots, Action<string>? unknown = null)
    {
        if (bones.Length == 0 && roots.Length == 0) return null;
        var mask = new float[names.Length];
        foreach (var bone in bones)
        {
            var i = Find(names, bone);
            if (i >= 0) mask[i] = 1f;
            else unknown?.Invoke(bone);
        }
        foreach (var root in roots)
        {
            var r = Find(names, root);
            if (r < 0)
            {
                unknown?.Invoke(root);
                continue;
            }
            for (var i = 0; i < names.Length; i++)
                if (IsInSubtree(parents, i, r)) mask[i] = 1f;
        }
        return mask;
    }

    /// <summary>Whether <paramref name="bone"/> is <paramref name="root"/> or below it.</summary>
    public static bool IsInSubtree(ReadOnlySpan<int> parents, int bone, int root)
    {
        for (var steps = 0; bone >= 0 && steps <= parents.Length; steps++)
        {
            if (bone == root) return true;
            bone = (uint)bone < (uint)parents.Length ? parents[bone] : -1;
        }
        return false;
    }

    /// <summary>
    /// A bone index by name: exact first, then ignoring case, then a name cut to 31 characters as before M24 matching the
    /// bone it begins; -1 if missing.
    /// </summary>
    public static int Find(ReadOnlySpan<string> names, string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        for (var i = 0; i < names.Length; i++)
            if (string.Equals(names[i], name, StringComparison.Ordinal)) return i;
        for (var i = 0; i < names.Length; i++)
            if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        if (!Yeti.Animation.AnimationNames.WasCut(name)) return -1;
        for (var i = 0; i < names.Length; i++)
            if (names[i] is { } full && full.Length > name.Length && full.StartsWith(name, StringComparison.Ordinal)) return i;
        return -1;
    }

    private static Vector3 Divide(Vector3 a, Vector3 b) =>
        new(b.X != 0 ? a.X / b.X : a.X, b.Y != 0 ? a.Y / b.Y : a.Y, b.Z != 0 ? a.Z / b.Z : a.Z);
}

/// <summary>
/// Scratch poses for one bone count, rented and returned in stack order while a graph is evaluated. Grows to the
/// deepest nesting once, then never allocates (rule 7). One pool per skeleton size, owned by <see cref="Animators"/>.
/// </summary>
internal sealed class PosePool(int bones)
{
    private BonePose[][] _items = new BonePose[4][];
    private int _top;

    public int Bones => bones;

    /// <summary>How many are rented right now (0 between evaluations).</summary>
    public int InUse => _top;

    public BonePose[] Rent()
    {
        if (_top == _items.Length) Array.Resize(ref _items, _items.Length * 2);
        return _items[_top++] ??= new BonePose[bones];
    }

    /// <summary>Returns the most recently rented pose.</summary>
    public void Return() => _top--;
}
