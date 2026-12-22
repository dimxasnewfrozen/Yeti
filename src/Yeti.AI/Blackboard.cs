using System.Globalization;
using System.Numerics;

namespace Yeti.AI;

/// <summary>The type of a <see cref="Blackboard"/> key.</summary>
public enum BlackboardType
{
    /// <summary>True or false.</summary>
    Bool,

    /// <summary>A 32-bit integer.</summary>
    Int,

    /// <summary>A float.</summary>
    Float,

    /// <summary>A position or direction.</summary>
    Vector3,

    /// <summary>An entity (a target, an item).</summary>
    Entity,

    /// <summary>A string (a state name, a tag).</summary>
    String,
}

/// <summary>
/// Told when a <see cref="Blackboard"/> key changes value (<see cref="Blackboard.Observe"/>). Called synchronously from
/// the setter, on the thread that set it.
/// </summary>
public interface IBlackboardObserver
{
    /// <summary><paramref name="key"/> of <paramref name="blackboard"/> changed (set to a different value, or cleared).</summary>
    void OnBlackboardChanged(Blackboard blackboard, int key);
}

/// <summary>
/// A blackboard key named in a behaviour's parameters: a field of this type in an <see cref="IBehaviourAction"/>,
/// <see cref="ICondition"/> or <see cref="IUtilityInput"/> takes a key name from the asset, resolved to the agent's
/// blackboard when the behaviour is created. Pass it to the <see cref="Blackboard"/> getters and setters.
/// </summary>
public readonly struct BlackboardKeyRef : IEquatable<BlackboardKeyRef>
{
    /// <summary>A resolved reference.</summary>
    public BlackboardKeyRef(string? name, int index)
    {
        Name = name;
        Index = index;
    }

    /// <summary>The key's name as the asset gives it (null when none was given).</summary>
    public string? Name { get; }

    /// <summary>The key's index in the agent's blackboard; -1 when unresolved.</summary>
    public int Index { get; }

    /// <summary>Whether it names a key of the blackboard.</summary>
    public bool IsValid => Index >= 0 && Name != null;

    /// <inheritdoc />
    public bool Equals(BlackboardKeyRef other) => Index == other.Index && Name == other.Name;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is BlackboardKeyRef other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Name, Index);

    /// <summary>Equality.</summary>
    public static bool operator ==(BlackboardKeyRef a, BlackboardKeyRef b) => a.Equals(b);

    /// <summary>Inequality.</summary>
    public static bool operator !=(BlackboardKeyRef a, BlackboardKeyRef b) => !a.Equals(b);

    /// <inheritdoc />
    public override string ToString() => Name ?? "(none)";
}

/// <summary>
/// An agent's memory: typed keys (<see cref="BlackboardType"/>) by name and index. Behaviour trees and utility brains
/// read and write it; perception writes what it senses; game code can read and write it too. Each key is either unset
/// or holds a value of its type.
/// </summary>
/// <remarks>
/// <para><b>Shared keys:</b> a key added with <c>shared: true</c> lives on <see cref="Shared"/> (a group's board,
/// <see cref="AIAgents.GetSharedBlackboard"/>) while one is set, so every agent of the group sees the same value.
/// Without a shared board it behaves like a local key.</para>
/// <para><b>Observing:</b> every key has a <see cref="VersionOf">version</see> that goes up when its value changes, and
/// <see cref="Observe"/> registers an <see cref="IBlackboardObserver"/>. Setting a key to the value it already holds
/// changes nothing. Behaviour tree decorators with aborts use the versions to re-check only when their key changed.</para>
/// <para>Index-based access doesn't allocate; name-based access does a dictionary lookup. Not thread-safe.</para>
/// </remarks>
public sealed class Blackboard
{
    /// <summary>One key's value; the field that holds it depends on <see cref="Type"/>.</summary>
    private struct Slot
    {
        public string Name;
        public BlackboardType Type;
        public bool Shared;
        public int SharedIndex; // in _shared, or -1
        public bool IsSet;
        public int Version;
        public int Int;
        public float Float;
        public Vector3 Vector;
        public Entity Entity;
        public string? String;
        public List<IBlackboardObserver>? Observers;
    }

    private Slot[] _slots = new Slot[8];
    private int _count;
    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);
    private Blackboard? _shared;

    /// <summary>The number of keys.</summary>
    public int Count => _count;

    /// <summary>
    /// The group board shared keys live on, or null (shared keys are then local). Setting it binds the shared keys,
    /// adding them to the shared board when it lacks them.
    /// </summary>
    /// <exception cref="ArgumentException">The board is this one.</exception>
    /// <exception cref="InvalidOperationException">The shared board has a key of the same name with another type.</exception>
    public Blackboard? Shared
    {
        get => _shared;
        set
        {
            if (ReferenceEquals(value, this)) throw new ArgumentException("A blackboard can't share with itself.", nameof(value));
            _shared = value;
            for (var i = 0; i < _count; i++) BindShared(i);
        }
    }

    /// <summary>A key's name.</summary>
    public string NameOf(int key) => Check(key).Name;

    /// <summary>A key's type.</summary>
    public BlackboardType TypeOf(int key) => Check(key).Type;

    /// <summary>Whether a key was added as shared.</summary>
    public bool IsShared(int key) => Check(key).Shared;

    /// <summary>The index of the key named <paramref name="name"/>, or -1.</summary>
    public int Find(string? name) => name != null && _byName.TryGetValue(name, out var i) ? i : -1;

    /// <summary>A reference to the key named <paramref name="name"/> (invalid when there is none).</summary>
    public BlackboardKeyRef Ref(string? name) => new(name, Find(name));

    /// <summary>
    /// Adds a key, unset, and returns its index; returns the existing index when a key of that name and type exists.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <exception cref="InvalidOperationException">A key of that name has another type.</exception>
    public int Add(string name, BlackboardType type, bool shared = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (_byName.TryGetValue(name, out var existing))
        {
            ref var s = ref _slots[existing];
            if (s.Type != type)
                throw new InvalidOperationException($"Blackboard key '{name}' is a {s.Type}, not a {type}.");
            if (shared && !s.Shared)
            {
                s.Shared = true;
                BindShared(existing);
            }
            return existing;
        }
        if (_count == _slots.Length) Array.Resize(ref _slots, _count * 2);
        var index = _count++;
        _slots[index] = new Slot { Name = name, Type = type, Shared = shared, SharedIndex = -1 };
        _byName[name] = index;
        BindShared(index);
        return index;
    }

    /// <summary>Changes a key's type, unsetting it (a behaviour tree asset that changed on hot reload).</summary>
    public void Retype(int key, BlackboardType type)
    {
        ref var s = ref Check(key);
        if (s.Type == type) return;
        s.Type = type;
        Clear(key);
        BindShared(key);
    }

    private void BindShared(int key)
    {
        ref var s = ref _slots[key];
        s.SharedIndex = -1;
        if (!s.Shared || _shared == null) return;
        s.SharedIndex = _shared.Add(s.Name, s.Type);
    }

    private ref Slot Check(int key)
    {
        if ((uint)key >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(key), key, "No such blackboard key.");
        return ref _slots[key];
    }

    // The slot holding the value: this board's or, for a bound shared key, the shared board's.
    private ref Slot Value(int key, out Blackboard owner, out int index)
    {
        ref var s = ref Check(key);
        if (s.SharedIndex >= 0 && _shared != null)
        {
            owner = _shared;
            index = s.SharedIndex;
            return ref _shared._slots[index];
        }
        owner = this;
        index = key;
        return ref s;
    }

    private ref Slot Typed(int key, BlackboardType type, out Blackboard owner, out int index)
    {
        ref var s = ref Value(key, out owner, out index);
        if (s.Type != type) throw new InvalidOperationException($"Blackboard key '{s.Name}' is a {s.Type}, not a {type}.");
        return ref s;
    }

    private void Changed(ref Slot slot, int index)
    {
        slot.Version++;
        var observers = slot.Observers;
        if (observers == null) return;
        for (var i = 0; i < observers.Count; i++) observers[i].OnBlackboardChanged(this, index);
    }

    // ---------------------------------------------------------------- state

    /// <summary>Whether the key holds a value.</summary>
    public bool IsSet(int key) => Value(key, out _, out _).IsSet;

    /// <summary>Whether the key named <paramref name="name"/> exists and holds a value.</summary>
    public bool IsSet(string name) => Find(name) is var i && i >= 0 && IsSet(i);

    /// <summary>
    /// How many times the key's value has changed (on a bound shared key: the shared value's). Compare with an earlier
    /// read to see whether it changed since.
    /// </summary>
    public int VersionOf(int key) => Value(key, out _, out _).Version;

    /// <summary>Unsets the key.</summary>
    public void Clear(int key)
    {
        ref var s = ref Value(key, out var owner, out var index);
        if (!s.IsSet) return;
        s.IsSet = false;
        s.Int = 0;
        s.Float = 0;
        s.Vector = default;
        s.Entity = default;
        s.String = null;
        owner.Changed(ref s, index);
    }

    /// <summary>Unsets every key of this board (shared keys included).</summary>
    public void ClearAll()
    {
        for (var i = 0; i < _count; i++) Clear(i);
    }

    /// <summary>
    /// Registers <paramref name="observer"/> for changes of <paramref name="key"/>. On a bound shared key it observes the
    /// shared value (and is called with the shared board and its index). Registering allocates once per key.
    /// </summary>
    public void Observe(int key, IBlackboardObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        ref var s = ref Value(key, out _, out _);
        (s.Observers ??= []).Add(observer);
    }

    /// <summary>Removes an observer added with <see cref="Observe"/>; false if it wasn't registered.</summary>
    public bool Unobserve(int key, IBlackboardObserver observer)
    {
        ref var s = ref Value(key, out _, out _);
        return s.Observers?.Remove(observer) ?? false;
    }

    // ---------------------------------------------------------------- typed access

    /// <summary>A bool key's value (false when unset).</summary>
    public bool GetBool(int key) => Typed(key, BlackboardType.Bool, out _, out _).Int != 0;

    /// <summary>An int key's value (0 when unset).</summary>
    public int GetInt(int key) => Typed(key, BlackboardType.Int, out _, out _).Int;

    /// <summary>A float key's value (0 when unset).</summary>
    public float GetFloat(int key) => Typed(key, BlackboardType.Float, out _, out _).Float;

    /// <summary>A Vector3 key's value (zero when unset).</summary>
    public Vector3 GetVector3(int key) => Typed(key, BlackboardType.Vector3, out _, out _).Vector;

    /// <summary>An entity key's value (the null entity when unset).</summary>
    public Entity GetEntity(int key) => Typed(key, BlackboardType.Entity, out _, out _).Entity;

    /// <summary>A string key's value (null when unset).</summary>
    public string? GetString(int key) => Typed(key, BlackboardType.String, out _, out _).String;

    /// <summary>
    /// A key as a number: bool (0 or 1), int or float; for a Vector3 its length; 1 for a set entity or string. 0 when
    /// unset. For utility considerations.
    /// </summary>
    public float GetNumber(int key)
    {
        ref var s = ref Value(key, out _, out _);
        if (!s.IsSet) return 0f;
        return s.Type switch
        {
            BlackboardType.Bool or BlackboardType.Int => s.Int,
            BlackboardType.Float => s.Float,
            BlackboardType.Vector3 => s.Vector.Length(),
            _ => 1f,
        };
    }

    /// <summary>Sets a bool key.</summary>
    public void SetBool(int key, bool value) => SetInt(key, BlackboardType.Bool, value ? 1 : 0);

    /// <summary>Sets an int key.</summary>
    public void SetInt(int key, int value) => SetInt(key, BlackboardType.Int, value);

    private void SetInt(int key, BlackboardType type, int value)
    {
        ref var s = ref Typed(key, type, out var owner, out var index);
        if (s.IsSet && s.Int == value) return;
        s.IsSet = true;
        s.Int = value;
        owner.Changed(ref s, index);
    }

    /// <summary>Sets a float key.</summary>
    public void SetFloat(int key, float value)
    {
        ref var s = ref Typed(key, BlackboardType.Float, out var owner, out var index);
        if (s.IsSet && s.Float.Equals(value)) return;
        s.IsSet = true;
        s.Float = value;
        owner.Changed(ref s, index);
    }

    /// <summary>Sets a Vector3 key.</summary>
    public void SetVector3(int key, Vector3 value)
    {
        ref var s = ref Typed(key, BlackboardType.Vector3, out var owner, out var index);
        if (s.IsSet && s.Vector.Equals(value)) return;
        s.IsSet = true;
        s.Vector = value;
        owner.Changed(ref s, index);
    }

    /// <summary>Sets an entity key (the null entity unsets it).</summary>
    public void SetEntity(int key, Entity value)
    {
        if (value == default)
        {
            Typed(key, BlackboardType.Entity, out _, out _);
            Clear(key);
            return;
        }
        ref var s = ref Typed(key, BlackboardType.Entity, out var owner, out var index);
        if (s.IsSet && s.Entity == value) return;
        s.IsSet = true;
        s.Entity = value;
        owner.Changed(ref s, index);
    }

    /// <summary>Sets a string key (null unsets it).</summary>
    public void SetString(int key, string? value)
    {
        if (value == null)
        {
            Typed(key, BlackboardType.String, out _, out _);
            Clear(key);
            return;
        }
        ref var s = ref Typed(key, BlackboardType.String, out var owner, out var index);
        if (s.IsSet && string.Equals(s.String, value, StringComparison.Ordinal)) return;
        s.IsSet = true;
        s.String = value;
        owner.Changed(ref s, index);
    }

    // ---------------------------------------------------------------- by reference and by name

    /// <summary>A bool key's value.</summary>
    public bool GetBool(BlackboardKeyRef key) => GetBool(key.Index);

    /// <summary>An int key's value.</summary>
    public int GetInt(BlackboardKeyRef key) => GetInt(key.Index);

    /// <summary>A float key's value.</summary>
    public float GetFloat(BlackboardKeyRef key) => GetFloat(key.Index);

    /// <summary>A Vector3 key's value.</summary>
    public Vector3 GetVector3(BlackboardKeyRef key) => GetVector3(key.Index);

    /// <summary>An entity key's value.</summary>
    public Entity GetEntity(BlackboardKeyRef key) => GetEntity(key.Index);

    /// <summary>A string key's value.</summary>
    public string? GetString(BlackboardKeyRef key) => GetString(key.Index);

    /// <summary>Whether the referenced key is valid and set.</summary>
    public bool IsSet(BlackboardKeyRef key) => key.IsValid && IsSet(key.Index);

    /// <summary>Sets a bool key.</summary>
    public void SetBool(BlackboardKeyRef key, bool value) => SetBool(key.Index, value);

    /// <summary>Sets an int key.</summary>
    public void SetInt(BlackboardKeyRef key, int value) => SetInt(key.Index, value);

    /// <summary>Sets a float key.</summary>
    public void SetFloat(BlackboardKeyRef key, float value) => SetFloat(key.Index, value);

    /// <summary>Sets a Vector3 key.</summary>
    public void SetVector3(BlackboardKeyRef key, Vector3 value) => SetVector3(key.Index, value);

    /// <summary>Sets an entity key.</summary>
    public void SetEntity(BlackboardKeyRef key, Entity value) => SetEntity(key.Index, value);

    /// <summary>Sets a string key.</summary>
    public void SetString(BlackboardKeyRef key, string? value) => SetString(key.Index, value);

    /// <summary>A bool key's value by name.</summary>
    /// <exception cref="KeyNotFoundException">There is no such key.</exception>
    public bool GetBool(string name) => GetBool(Require(name));

    /// <summary>An int key's value by name.</summary>
    /// <exception cref="KeyNotFoundException">There is no such key.</exception>
    public int GetInt(string name) => GetInt(Require(name));

    /// <summary>A float key's value by name.</summary>
    /// <exception cref="KeyNotFoundException">There is no such key.</exception>
    public float GetFloat(string name) => GetFloat(Require(name));

    /// <summary>A Vector3 key's value by name.</summary>
    /// <exception cref="KeyNotFoundException">There is no such key.</exception>
    public Vector3 GetVector3(string name) => GetVector3(Require(name));

    /// <summary>An entity key's value by name.</summary>
    /// <exception cref="KeyNotFoundException">There is no such key.</exception>
    public Entity GetEntity(string name) => GetEntity(Require(name));

    /// <summary>A string key's value by name.</summary>
    /// <exception cref="KeyNotFoundException">There is no such key.</exception>
    public string? GetString(string name) => GetString(Require(name));

    /// <summary>Sets a bool key by name, adding it if missing.</summary>
    public void SetBool(string name, bool value) => SetBool(Add(name, BlackboardType.Bool), value);

    /// <summary>Sets an int key by name, adding it if missing.</summary>
    public void SetInt(string name, int value) => SetInt(Add(name, BlackboardType.Int), value);

    /// <summary>Sets a float key by name, adding it if missing.</summary>
    public void SetFloat(string name, float value) => SetFloat(Add(name, BlackboardType.Float), value);

    /// <summary>Sets a Vector3 key by name, adding it if missing.</summary>
    public void SetVector3(string name, Vector3 value) => SetVector3(Add(name, BlackboardType.Vector3), value);

    /// <summary>Sets an entity key by name, adding it if missing.</summary>
    public void SetEntity(string name, Entity value) => SetEntity(Add(name, BlackboardType.Entity), value);

    /// <summary>Sets a string key by name, adding it if missing.</summary>
    public void SetString(string name, string? value) => SetString(Add(name, BlackboardType.String), value);

    private int Require(string name) =>
        Find(name) is var i && i >= 0 ? i : throw new KeyNotFoundException($"The blackboard has no key '{name}'.");

    // ---------------------------------------------------------------- text (assets, tools)

    /// <summary>
    /// Sets the key from text as assets write it (invariant culture): <c>true</c>/<c>false</c>, numbers, a vector as
    /// <c>"x, y, z"</c>, a string as is. Null or empty unsets the key. Entities can't be given as text. False (nothing
    /// changed) when the text doesn't parse.
    /// </summary>
    public bool TrySetText(int key, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            Clear(key);
            return true;
        }
        switch (TypeOf(key))
        {
            case BlackboardType.Bool when TryParseBool(text, out var b): SetBool(key, b); return true;
            case BlackboardType.Int when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n): SetInt(key, n); return true;
            case BlackboardType.Float when TryParseFloat(text, out var f): SetFloat(key, f); return true;
            case BlackboardType.Vector3 when TryParseVector3(text, out var v): SetVector3(key, v); return true;
            case BlackboardType.String: SetString(key, text); return true;
            default: return false;
        }
    }

    /// <summary>The key's value as text (what <see cref="TrySetText"/> reads back), or <c>"(unset)"</c>. Allocates: for tools.</summary>
    public string FormatValue(int key)
    {
        ref var s = ref Value(key, out _, out _);
        if (!s.IsSet) return "(unset)";
        return s.Type switch
        {
            BlackboardType.Bool => s.Int != 0 ? "true" : "false",
            BlackboardType.Int => s.Int.ToString(CultureInfo.InvariantCulture),
            BlackboardType.Float => s.Float.ToString("0.###", CultureInfo.InvariantCulture),
            BlackboardType.Vector3 => FormatVector3(s.Vector),
            BlackboardType.Entity => s.Entity.ToString(),
            _ => s.String ?? "",
        };
    }

    /// <summary>Parses <c>true</c>/<c>false</c> (any case) or <c>1</c>/<c>0</c>.</summary>
    public static bool TryParseBool(string? text, out bool value)
    {
        value = false;
        if (text == null) return false;
        var t = text.Trim();
        if (t == "1" || t.Equals("true", StringComparison.OrdinalIgnoreCase)) return value = true;
        return t == "0" || t.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Parses a float in the invariant culture.</summary>
    public static bool TryParseFloat(string? text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    /// <summary>Parses <c>"x, y, z"</c> (commas or spaces between) in the invariant culture.</summary>
    public static bool TryParseVector3(string? text, out Vector3 value)
    {
        value = default;
        if (text == null) return false;
        var parts = text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 3 || !TryParseFloat(parts[0], out var x) || !TryParseFloat(parts[1], out var y) || !TryParseFloat(parts[2], out var z))
            return false;
        value = new Vector3(x, y, z);
        return true;
    }

    /// <summary>Writes a vector as <see cref="TryParseVector3"/> reads it.</summary>
    public static string FormatVector3(Vector3 v) =>
        string.Create(CultureInfo.InvariantCulture, $"{v.X:0.###}, {v.Y:0.###}, {v.Z:0.###}");
}
