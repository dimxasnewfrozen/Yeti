using System.Diagnostics.CodeAnalysis;
using Yeti.Scenes;

namespace Yeti.Animation;

/// <summary>The kind of value an <see cref="AnimationParameter"/> holds.</summary>
public enum AnimationParameterType : byte
{
    /// <summary>An empty slot.</summary>
    None,

    /// <summary>A float (<see cref="AnimationParameter.Float"/>), e.g. a speed or a direction.</summary>
    Float,

    /// <summary>An integer (<see cref="AnimationParameter.Int"/>), e.g. a weapon type.</summary>
    Int,

    /// <summary>A bool (<see cref="AnimationParameter.Int"/> is 0 or 1), e.g. grounded.</summary>
    Bool,

    /// <summary>
    /// A one-shot signal, e.g. jump: <see cref="AnimationParameters.SetTrigger"/> counts it in
    /// <see cref="AnimationParameter.Int"/>, and each animation graph consumes it once (see <see cref="AnimationParameters"/>).
    /// </summary>
    Trigger,
}

/// <summary>One named value in <see cref="AnimationParameters"/>. Plain data; use the component's methods to change it.</summary>
public struct AnimationParameter
{
    /// <summary>The parameter's name (exact, case-sensitive); null for an empty slot.</summary>
    public string? Name;

    /// <summary>What kind of value it is.</summary>
    public AnimationParameterType Type;

    /// <summary>The value of a <see cref="AnimationParameterType.Float"/> parameter.</summary>
    public float Float;

    /// <summary>
    /// The value of an <see cref="AnimationParameterType.Int"/>, 0 or 1 for a <see cref="AnimationParameterType.Bool"/>,
    /// and for a <see cref="AnimationParameterType.Trigger"/> how many times it was set (it only grows, wrapping).
    /// </summary>
    public int Int;

    /// <summary>For a <see cref="AnimationParameterType.Trigger"/>: the count up to which it was reset (<see cref="AnimationParameters.ResetTrigger"/>).</summary>
    public int Cancelled;

    /// <summary>The value as a number, for comparisons: <see cref="Float"/> for floats, <see cref="Int"/> otherwise.</summary>
    public readonly float Number => Type == AnimationParameterType.Float ? Float : Int;

    /// <inheritdoc />
    public override readonly string ToString() => Type switch
    {
        AnimationParameterType.None => "(empty)",
        AnimationParameterType.Float => $"{Name} = {Float}",
        AnimationParameterType.Bool => $"{Name} = {Int != 0}",
        AnimationParameterType.Trigger => $"{Name} (trigger, set {Int}x)",
        _ => $"{Name} = {Int}",
    };
}

/// <summary>
/// Named float, int, bool and trigger values that drive an entity's animation (speed, grounded, jump, ...). Headless:
/// shared gameplay and servers set them, and the client's animation graph (<c>AnimationGraphPlayer</c> in Yeti.Client)
/// only reads them, so gameplay code never references the client.
/// </summary>
/// <remarks>
/// <code>
/// ref var anim = ref player.Get&lt;AnimationParameters&gt;();
/// anim.SetFloat("speed", velocity.Length());
/// anim.SetBool("grounded", onGround);
/// if (jumped) anim.SetTrigger("jump");
/// // or, adding the component when missing: player.SetAnimationFloat("speed", v);
/// </code>
/// <para><b>Fixed capacity.</b> At most <see cref="Capacity"/> (16) parameters, held in fixed fields rather than an array,
/// so the component is plain data that saves in scenes (empty slots are left out) and replicates with Yeti.Net's field
/// codec, which rejects arrays and lists (D-038). Setting a new name when every slot is used throws. Names are exact
/// (case-sensitive); setting a parameter with another type changes its type.</para>
/// <para><b>Triggers are counters.</b> <see cref="SetTrigger"/> increments a count instead of raising a flag, and each
/// animation graph remembers, on its own client, the count it has consumed: a transition whose condition is the
/// trigger fires once per <see cref="SetTrigger"/>, and the graph never writes back. That keeps triggers right when
/// the component is replicated: the server never learns that a client consumed one, a snapshot can't re-arm a consumed
/// trigger, and a client that joins late, or a graph that starts or reloads, treats every earlier trigger as consumed.
/// <see cref="ResetTrigger"/> cancels what hasn't been consumed yet. A trigger set several times before a graph could
/// consume it fires once. If gameplay must know that an animation happened, keep that in gameplay state; the
/// parameter only asks for it.</para>
/// </remarks>
[SceneName("yeti.animation-parameters")]
public struct AnimationParameters : IComponent
{
    /// <summary>The most parameters one component holds: 16.</summary>
    public const int Capacity = 16;

    // Fixed fields, not an array: arrays don't replicate with the field codec (D-038). Empty slots aren't saved.
    /// <summary>Slot 0.</summary>
    [OmitDefault] public AnimationParameter P0;
    /// <summary>Slot 1.</summary>
    [OmitDefault] public AnimationParameter P1;
    /// <summary>Slot 2.</summary>
    [OmitDefault] public AnimationParameter P2;
    /// <summary>Slot 3.</summary>
    [OmitDefault] public AnimationParameter P3;
    /// <summary>Slot 4.</summary>
    [OmitDefault] public AnimationParameter P4;
    /// <summary>Slot 5.</summary>
    [OmitDefault] public AnimationParameter P5;
    /// <summary>Slot 6.</summary>
    [OmitDefault] public AnimationParameter P6;
    /// <summary>Slot 7.</summary>
    [OmitDefault] public AnimationParameter P7;
    /// <summary>Slot 8.</summary>
    [OmitDefault] public AnimationParameter P8;
    /// <summary>Slot 9.</summary>
    [OmitDefault] public AnimationParameter P9;
    /// <summary>Slot 10.</summary>
    [OmitDefault] public AnimationParameter P10;
    /// <summary>Slot 11.</summary>
    [OmitDefault] public AnimationParameter P11;
    /// <summary>Slot 12.</summary>
    [OmitDefault] public AnimationParameter P12;
    /// <summary>Slot 13.</summary>
    [OmitDefault] public AnimationParameter P13;
    /// <summary>Slot 14.</summary>
    [OmitDefault] public AnimationParameter P14;
    /// <summary>Slot 15.</summary>
    [OmitDefault] public AnimationParameter P15;

    /// <summary>Slot <paramref name="index"/> (0..<see cref="Capacity"/> - 1), by reference.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..15.</exception>
    [UnscopedRef]
    public ref AnimationParameter this[int index]
    {
        get
        {
            switch (index)
            {
                case 0: return ref P0;
                case 1: return ref P1;
                case 2: return ref P2;
                case 3: return ref P3;
                case 4: return ref P4;
                case 5: return ref P5;
                case 6: return ref P6;
                case 7: return ref P7;
                case 8: return ref P8;
                case 9: return ref P9;
                case 10: return ref P10;
                case 11: return ref P11;
                case 12: return ref P12;
                case 13: return ref P13;
                case 14: return ref P14;
                case 15: return ref P15;
                default: throw new ArgumentOutOfRangeException(nameof(index), index, $"Animation parameter slots are 0..{Capacity - 1}.");
            }
        }
    }

    /// <summary>How many slots are in use.</summary>
    public readonly int Count
    {
        get
        {
            var n = 0;
            for (var i = 0; i < Capacity; i++)
                if (Slot(i).Type != AnimationParameterType.None) n++;
            return n;
        }
    }

    /// <summary>The slot index of the parameter named <paramref name="name"/> (exact match), or -1.</summary>
    public readonly int Find(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        for (var i = 0; i < Capacity; i++)
        {
            ref readonly var p = ref Slot(i);
            if (p.Type != AnimationParameterType.None && (ReferenceEquals(p.Name, name) || string.Equals(p.Name, name, StringComparison.Ordinal)))
                return i;
        }
        return -1;
    }

    /// <summary>Whether a parameter named <paramref name="name"/> exists.</summary>
    public readonly bool Contains(string name) => Find(name) >= 0;

    /// <summary>The parameter named <paramref name="name"/>, if it exists.</summary>
    public readonly bool TryGet(string name, out AnimationParameter parameter)
    {
        var i = Find(name);
        parameter = i >= 0 ? Slot(i) : default;
        return i >= 0;
    }

    /// <summary>Sets a float parameter, creating it if needed.</summary>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="InvalidOperationException">It is new and all <see cref="Capacity"/> slots are used.</exception>
    public void SetFloat(string name, float value)
    {
        ref var p = ref Ensure(name, AnimationParameterType.Float);
        p.Float = value;
    }

    /// <summary>Sets an int parameter, creating it if needed.</summary>
    /// <inheritdoc cref="SetFloat" path="/exception"/>
    public void SetInt(string name, int value)
    {
        ref var p = ref Ensure(name, AnimationParameterType.Int);
        p.Int = value;
    }

    /// <summary>Sets a bool parameter, creating it if needed.</summary>
    /// <inheritdoc cref="SetFloat" path="/exception"/>
    public void SetBool(string name, bool value)
    {
        ref var p = ref Ensure(name, AnimationParameterType.Bool);
        p.Int = value ? 1 : 0;
    }

    /// <summary>Fires a trigger (creating it if needed): each animation graph consumes it once (see the remarks).</summary>
    /// <inheritdoc cref="SetFloat" path="/exception"/>
    public void SetTrigger(string name)
    {
        ref var p = ref Ensure(name, AnimationParameterType.Trigger);
        p.Int = unchecked(p.Int + 1);
    }

    /// <summary>Cancels a trigger that hasn't been consumed yet. Does nothing if there is no such trigger.</summary>
    public void ResetTrigger(string name)
    {
        var i = Find(name);
        if (i < 0) return;
        ref var p = ref this[i];
        if (p.Type == AnimationParameterType.Trigger) p.Cancelled = p.Int;
    }

    /// <summary>A parameter's value as a float (an int or bool converted; triggers give their count); 0 if missing.</summary>
    public readonly float GetFloat(string name) => Find(name) is var i and >= 0 ? Slot(i).Number : 0f;

    /// <summary>A parameter's value as an int (a float truncated); 0 if missing.</summary>
    public readonly int GetInt(string name) => Find(name) is var i and >= 0 ? Slot(i).Type == AnimationParameterType.Float ? (int)Slot(i).Float : Slot(i).Int : 0;

    /// <summary>Whether a parameter is non-zero; false if missing.</summary>
    public readonly bool GetBool(string name) => GetFloat(name) != 0f;

    /// <summary>Removes a parameter, freeing its slot. Returns whether it existed.</summary>
    public bool Remove(string name)
    {
        var i = Find(name);
        if (i < 0) return false;
        this[i] = default;
        return true;
    }

    /// <summary>Empties every slot.</summary>
    public void Clear()
    {
        for (var i = 0; i < Capacity; i++) this[i] = default;
    }

    /// <summary>Slot <paramref name="index"/>, read-only by reference (no copy; usable on a readonly or <c>in</c> component).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..15.</exception>
    [UnscopedRef]
    public readonly ref readonly AnimationParameter Slot(int index) =>
        ref System.Runtime.CompilerServices.Unsafe.AsRef(in this)[index];

    /// <summary>The slot named <paramref name="name"/>, created (or retyped) as <paramref name="type"/>.</summary>
    [UnscopedRef]
    private ref AnimationParameter Ensure(string name, AnimationParameterType type)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var i = Find(name);
        if (i < 0)
        {
            for (var k = 0; k < Capacity && i < 0; k++)
                if (this[k].Type == AnimationParameterType.None) i = k;
            if (i < 0)
                throw new InvalidOperationException($"AnimationParameters holds at most {Capacity} parameters; '{name}' doesn't fit. Remove one or reuse a name.");
            this[i] = new AnimationParameter { Name = name, Type = type };
        }
        ref var p = ref this[i];
        if (p.Type != type)
        {
            p.Type = type;
            p.Float = 0f;
            p.Int = p.Cancelled = 0;
        }
        return ref p;
    }

    /// <inheritdoc />
    public override readonly string ToString() => $"AnimationParameters({Count} of {Capacity})";
}

/// <summary>
/// Sets <see cref="AnimationParameters"/> on an entity, adding the component when it's missing: the small helper shared
/// gameplay (and servers) use to drive client animation graphs.
/// </summary>
public static class AnimationParameterExtensions
{
    /// <summary>Sets a float parameter on <paramref name="entity"/>.</summary>
    public static void SetAnimationFloat(this Entity entity, string name, float value) => Params(entity).SetFloat(name, value);

    /// <summary>Sets an int parameter on <paramref name="entity"/>.</summary>
    public static void SetAnimationInt(this Entity entity, string name, int value) => Params(entity).SetInt(name, value);

    /// <summary>Sets a bool parameter on <paramref name="entity"/>.</summary>
    public static void SetAnimationBool(this Entity entity, string name, bool value) => Params(entity).SetBool(name, value);

    /// <summary>Fires a trigger on <paramref name="entity"/>.</summary>
    public static void SetAnimationTrigger(this Entity entity, string name) => Params(entity).SetTrigger(name);

    /// <summary>Cancels an unconsumed trigger on <paramref name="entity"/>.</summary>
    public static void ResetAnimationTrigger(this Entity entity, string name)
    {
        if (entity.Has<AnimationParameters>()) entity.Get<AnimationParameters>().ResetTrigger(name);
    }

    private static ref AnimationParameters Params(Entity entity)
    {
        if (!entity.Has<AnimationParameters>()) entity.Add(new AnimationParameters());
        return ref entity.Get<AnimationParameters>();
    }
}
