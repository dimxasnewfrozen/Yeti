namespace Yeti.Tiled;

/// <summary>
/// The custom properties of a Tiled map, layer, tileset tile or object: a read-only bag of typed values.
/// </summary>
/// <remarks>
/// Every getter takes a default that is returned when the property is missing or has another type.
/// Numeric getters convert between int and float. Class-typed properties are read with
/// <see cref="GetClass"/>; enum properties read as strings (several flag values are comma-separated).
/// </remarks>
public sealed class TiledProperties
{
    /// <summary>A property's Tiled type.</summary>
    internal enum Kind : byte { String, Int, Float, Bool, Color, File, Object, Class, Enum }

    /// <summary>A property's value; which field holds it depends on the kind.</summary>
    internal readonly record struct Value(Kind Kind, double Number, string? Text, TiledProperties? Class);

    private readonly Dictionary<string, Value> _values;

    internal TiledProperties(Dictionary<string, Value> values) => _values = values;

    /// <summary>A bag with no properties.</summary>
    public static TiledProperties Empty { get; } = new(new Dictionary<string, Value>(0));

    /// <summary>The number of properties.</summary>
    public int Count => _values.Count;

    /// <summary>The property names.</summary>
    public IEnumerable<string> Names => _values.Keys;

    /// <summary>Whether a property named <paramref name="name"/> exists, of any type.</summary>
    public bool Contains(string name) => _values.ContainsKey(name);

    /// <summary>Reads a bool property.</summary>
    public bool GetBool(string name, bool defaultValue = false) =>
        _values.TryGetValue(name, out var v) && v.Kind == Kind.Bool ? v.Number != 0 : defaultValue;

    /// <summary>Reads an int property (a float is truncated; an object reference gives the object id).</summary>
    public int GetInt(string name, int defaultValue = 0) =>
        _values.TryGetValue(name, out var v) && v.Kind is Kind.Int or Kind.Float or Kind.Object
            ? (int)v.Number
            : defaultValue;

    /// <summary>Reads a float property (an int is converted).</summary>
    public float GetFloat(string name, float defaultValue = 0f) =>
        _values.TryGetValue(name, out var v) && v.Kind is Kind.Float or Kind.Int ? (float)v.Number : defaultValue;

    /// <summary>Reads a string, file or enum property. File paths are returned as written in Tiled.</summary>
    public string GetString(string name, string defaultValue = "") =>
        _values.TryGetValue(name, out var v) && v.Kind is Kind.String or Kind.File or Kind.Enum && v.Text != null
            ? v.Text
            : defaultValue;

    /// <summary>Reads a color property, or <paramref name="defaultValue"/> if missing. A color left unset in Tiled reads as transparent.</summary>
    public Color GetColor(string name, Color defaultValue = default) =>
        _values.TryGetValue(name, out var v) && v.Kind == Kind.Color ? Color.FromRgba((uint)v.Number) : defaultValue;

    /// <summary>Reads a class-typed property's members, or <see cref="Empty"/> if missing.</summary>
    public TiledProperties GetClass(string name) =>
        _values.TryGetValue(name, out var v) && v.Kind == Kind.Class && v.Class != null ? v.Class : Empty;

    /// <inheritdoc />
    public override string ToString() => $"TiledProperties(Count: {Count})";
}
