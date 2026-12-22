using System.Collections;
using System.Numerics;
using System.Runtime.CompilerServices;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>Which values differ between the selected objects, in the shape of the component or script (its fields, and theirs).</summary>
internal sealed class MixedNode
{
    /// <summary>Whether anything here differs.</summary>
    public bool Any;

    /// <summary>For a vector or rotation: a bit per component that differs.</summary>
    public int Parts;

    /// <summary>For a nullable: some have a value and some don't.</summary>
    public bool Presence;

    /// <summary>For a struct (also inside a nullable): its fields, in <see cref="StructMeta.Fields"/> order.</summary>
    public MixedNode[]? Fields;

    /// <summary>The node of field <paramref name="index"/>, or null.</summary>
    public MixedNode? this[int index] => Fields?[index];
}

/// <summary>
/// A field to give the whole selection as it is on the edited object: its path from the component or script, and for a
/// vector the components (a bit each; 0: all of it).
/// </summary>
internal sealed record FieldSpread(PathStep[] Path, int Parts)
{
    /// <summary>A field of the component or script itself.</summary>
    public FieldSpread(System.Reflection.FieldInfo field, int parts = 0) : this([field], parts) { }
}

/// <summary>
/// Comparing component values field by field and carrying one object's edit over to others: only what the edit changed,
/// down to one axis of a vector. Pure, on boxed values described by <see cref="StructMeta"/>.
/// </summary>
internal static class MultiEdit
{
    /// <summary>Marks in <paramref name="node"/> every field whose value differs between <paramref name="a"/> and <paramref name="b"/>.</summary>
    public static void Compare(StructMeta meta, object a, object b, MixedNode node)
    {
        node.Fields ??= new MixedNode[meta.Fields.Length];
        for (var i = 0; i < meta.Fields.Length; i++)
        {
            var field = meta.Fields[i];
            var child = node.Fields[i] ??= new MixedNode();
            Compare(field.Value, field.Field.GetValue(a), field.Field.GetValue(b), child);
            node.Any |= child.Any;
        }
    }

    private static void Compare(ValueMeta meta, object? a, object? b, MixedNode node)
    {
        switch (meta.Kind)
        {
            case ValueKind.Vector2 or ValueKind.Vector3 or ValueKind.Vector4:
                node.Parts |= Differing(ToVector4(a!), ToVector4(b!), 0f);
                node.Any |= node.Parts != 0;
                break;
            case ValueKind.Quaternion:
                node.Parts |= Differing(new Vector4(FieldEditor.ToEulerDegrees((Quaternion)a!), 0), new Vector4(FieldEditor.ToEulerDegrees((Quaternion)b!), 0), 1e-3f);
                node.Any |= node.Parts != 0;
                break;
            case ValueKind.Struct:
                Compare(meta.Struct!, a!, b!, node);
                break;
            case ValueKind.Nullable when a != null && b != null:
                Compare(meta.Inner!, a, b, node);
                break;
            case ValueKind.Nullable:
                node.Presence |= a != null || b != null;
                node.Any |= node.Presence;
                break;
            default:
                node.Any |= !Same(meta, a, b);
                break;
        }
    }

    /// <summary>Whether two values are equal, comparing collections by their elements.</summary>
    public static bool Same(ValueMeta meta, object? a, object? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        switch (meta.Kind)
        {
            case ValueKind.Array or ValueKind.List:
            {
                var x = (IList)a;
                var y = (IList)b;
                if (x.Count != y.Count) return false;
                for (var i = 0; i < x.Count; i++)
                    if (!Same(meta.Element!, x[i], y[i])) return false;
                return true;
            }
            case ValueKind.Struct:
                foreach (var field in meta.Struct!.Fields)
                    if (!Same(field.Value, field.Field.GetValue(a), field.Field.GetValue(b))) return false;
                return true;
            case ValueKind.Nullable:
                return Same(meta.Inner!, a, b);
            default:
                return a.Equals(b);
        }
    }

    /// <summary>
    /// Gives <paramref name="target"/> (a box, changed in place) what an edit changed between <paramref name="before"/> and
    /// <paramref name="after"/>. With <paramref name="relative"/> numbers move by the same amount instead of becoming equal,
    /// so objects keep their offsets.
    /// </summary>
    public static void Transfer(StructMeta meta, object before, object after, object target, bool relative)
    {
        foreach (var field in meta.Fields)
        {
            var a = field.Field.GetValue(before);
            var b = field.Field.GetValue(after);
            if (Same(field.Value, a, b)) continue;
            field.Field.SetValue(target, Transfer(field.Value, a, b, field.Field.GetValue(target), relative));
        }
    }

    /// <summary><see cref="Transfer(StructMeta, object, object, object, bool)"/> for one value; returns the target's new one.</summary>
    public static object? Transfer(ValueMeta meta, object? before, object? after, object? target, bool relative)
    {
        switch (meta.Kind)
        {
            case ValueKind.Single when relative:
                return (float)target! + ((float)after! - (float)before!);
            case ValueKind.Vector2 or ValueKind.Vector3 or ValueKind.Vector4:
                return FromVector4(meta.Kind, Moved(ToVector4(before!), ToVector4(after!), ToVector4(target!), relative));
            case ValueKind.Quaternion:
            {
                var (a, b, t) = ((Quaternion)before!, (Quaternion)after!, (Quaternion)target!);
                if (relative) return Quaternion.Normalize(b * Quaternion.Inverse(Unit(a)) * Unit(t)); // the same turn
                return FieldEditor.FromEulerDegrees(Axes(FieldEditor.ToEulerDegrees(a), FieldEditor.ToEulerDegrees(b), FieldEditor.ToEulerDegrees(t)));
            }
            case ValueKind.Struct:
            {
                var copy = RuntimeHelpers.GetObjectValue(target!)!;
                Transfer(meta.Struct!, before!, after!, copy, relative);
                return copy;
            }
            case ValueKind.Nullable when before != null && after != null && target != null:
                return Transfer(meta.Inner!, before, after, target, relative);
            default:
                return SceneSchema.CopyValue(meta, after); // never shared between objects
        }
    }

    /// <summary>Gives <paramref name="target"/> (a box, changed in place) the value <paramref name="source"/> has at <paramref name="spread"/>'s path.</summary>
    public static void Copy(FieldSpread spread, object source, object target) => Copy(spread, 0, source, target);

    private static void Copy(FieldSpread spread, int index, object source, object target)
    {
        var step = spread.Path[index];
        var from = step.Get(source);
        var to = step.Get(target);
        if (index < spread.Path.Length - 1 && from != null && to != null)
        {
            Copy(spread, index + 1, from, to); // a boxed copy of a nested struct
            step.Set(target, to);
        }
        else step.Set(target, CopyParts(from, to, spread.Parts));
    }

    /// <summary><paramref name="from"/>, or <paramref name="to"/> with only the vector components in <paramref name="parts"/> taken from it.</summary>
    public static object? CopyParts(object? from, object? to, int parts)
    {
        if (parts == 0 || from == null || to == null) return from;
        if (from is Quaternion q) return FieldEditor.FromEulerDegrees(ToVector3(Pick(new Vector4(FieldEditor.ToEulerDegrees(q), 0), new Vector4(FieldEditor.ToEulerDegrees((Quaternion)to), 0))));
        var kind = from switch { Vector2 => ValueKind.Vector2, Vector3 => ValueKind.Vector3, _ => ValueKind.Vector4 };
        return FromVector4(kind, Pick(ToVector4(from), ToVector4(to)));

        Vector4 Pick(Vector4 source, Vector4 target)
        {
            for (var i = 0; i < 4; i++)
                if ((parts >> i & 1) != 0) target[i] = source[i];
            return target;
        }

        static Vector3 ToVector3(Vector4 v) => new(v.X, v.Y, v.Z);
    }

    /// <summary>The asset ids <paramref name="value"/> holds, at any depth, added to <paramref name="ids"/>.</summary>
    public static void CollectAssets(ValueMeta meta, object? value, List<int> ids)
    {
        if (value == null) return;
        switch (meta.Kind)
        {
            case ValueKind.AssetHandle:
                if (meta.Handle!.GetId(value) is > 0 and var id) ids.Add(id);
                break;
            case ValueKind.Struct:
                foreach (var field in meta.Struct!.Fields)
                    if (SceneSchema.HasReferences(field.Value)) CollectAssets(field.Value, field.Field.GetValue(value), ids);
                break;
            case ValueKind.Nullable:
                CollectAssets(meta.Inner!, value, ids);
                break;
            case ValueKind.Array or ValueKind.List when SceneSchema.HasReferences(meta.Element!):
                foreach (var item in (IList)value) CollectAssets(meta.Element!, item, ids);
                break;
        }
    }

    /// <summary>
    /// The references an edit that replaces <paramref name="before"/> with <paramref name="after"/> takes, or null when no
    /// asset changes. For edits that copy a handle rather than load one: it takes the new reference here.
    /// </summary>
    public static AssetRefs? References(AssetServer assets, ValueMeta meta, object? before, object? after)
    {
        if (!SceneSchema.HasReferences(meta)) return null;
        List<int> old = [], now = [];
        CollectAssets(meta, before, old);
        CollectAssets(meta, after, now);
        if (old.SequenceEqual(now)) return null;
        var changes = new (int Old, int New)[old.Count + now.Count];
        for (var i = 0; i < old.Count; i++) changes[i] = (old[i], 0);
        for (var i = 0; i < now.Count; i++)
        {
            changes[old.Count + i] = (0, now[i]);
            if (assets.GetPath(now[i]) != null) assets.AddRef(now[i]);
        }
        return new AssetRefs(assets, changes);
    }

    /// <summary><see cref="References(AssetServer, ValueMeta, object?, object?)"/> for a whole component or object.</summary>
    public static AssetRefs? References(AssetServer assets, StructMeta meta, object before, object after) =>
        References(assets, new ValueMeta(ValueKind.Struct, meta.Type) { Struct = meta }, before, after);

    private static int Differing(Vector4 a, Vector4 b, float tolerance)
    {
        var bits = 0;
        for (var i = 0; i < 4; i++)
            if (!a[i].Equals(b[i]) && !(MathF.Abs(a[i] - b[i]) <= tolerance)) bits |= 1 << i;
        return bits;
    }

    private static Vector4 Moved(Vector4 before, Vector4 after, Vector4 target, bool relative)
    {
        for (var i = 0; i < 4; i++)
            if (!before[i].Equals(after[i])) target[i] = relative ? target[i] + (after[i] - before[i]) : after[i];
        return target;
    }

    private static Vector3 Axes(Vector3 before, Vector3 after, Vector3 target)
    {
        for (var i = 0; i < 3; i++)
            if (MathF.Abs(before[i] - after[i]) > 1e-3f) target[i] = after[i];
        return target;
    }

    private static Quaternion Unit(Quaternion q) => q.LengthSquared() > 0 ? Quaternion.Normalize(q) : Quaternion.Identity;

    private static Vector4 ToVector4(object value) => value switch
    {
        Vector2 v => new Vector4(v, 0, 0),
        Vector3 v => new Vector4(v, 0),
        _ => (Vector4)value,
    };

    private static object FromVector4(ValueKind kind, Vector4 v) => kind switch
    {
        ValueKind.Vector2 => new Vector2(v.X, v.Y),
        ValueKind.Vector3 => new Vector3(v.X, v.Y, v.Z),
        _ => v,
    };
}
