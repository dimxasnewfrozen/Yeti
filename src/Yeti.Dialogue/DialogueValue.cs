using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yeti.Dialogue;

/// <summary>The type of a <see cref="DialogueValue"/>.</summary>
public enum DialogueValueType
{
    /// <summary>No value: an unset variable. Falsy, equal only to another none.</summary>
    None,

    /// <summary>A boolean.</summary>
    Bool,

    /// <summary>A 32-bit integer.</summary>
    Int,

    /// <summary>A 32-bit float.</summary>
    Float,

    /// <summary>A string.</summary>
    String,
}

/// <summary>
/// A dialogue variable's value: a bool, an int, a float or a string (or none, for an unset variable). A small
/// immutable struct; only strings hold a reference.
/// </summary>
/// <remarks>
/// <para><b>Truthiness</b> (conditions, <c>!</c>, <c>&amp;&amp;</c>, <c>||</c>): none is false, a bool is itself, a number
/// is true when non-zero, a string when non-empty.</para>
/// <para><b>Equality</b>: values of the same type compare by value (strings ordinally); an int and a float compare as
/// numbers; anything else is unequal, except none, which equals none.</para>
/// <para><b>JSON</b> (saves): none is <c>null</c>, a bool <c>true</c>/<c>false</c>, an int a plain number, a float a number
/// with a decimal point or exponent (so <c>2.0</c> reads back as a float), a string a string.</para>
/// </remarks>
[JsonConverter(typeof(DialogueValueJsonConverter))]
public readonly struct DialogueValue : IEquatable<DialogueValue>
{
    private readonly int _int;
    private readonly float _float;
    private readonly string? _string;

    private DialogueValue(DialogueValueType type, int i, float f, string? s)
    {
        Type = type;
        _int = i;
        _float = f;
        _string = s;
    }

    /// <summary>No value (an unset variable).</summary>
    public static readonly DialogueValue None = default;

    /// <summary>The value's type.</summary>
    public DialogueValueType Type { get; }

    /// <summary>Whether this is <see cref="None"/>.</summary>
    public bool IsNone => Type == DialogueValueType.None;

    /// <summary>Whether this is an int or a float.</summary>
    public bool IsNumber => Type is DialogueValueType.Int or DialogueValueType.Float;

    /// <summary>A bool value.</summary>
    public static DialogueValue Bool(bool value) => new(DialogueValueType.Bool, value ? 1 : 0, 0, null);

    /// <summary>An int value.</summary>
    public static DialogueValue Int(int value) => new(DialogueValueType.Int, value, 0, null);

    /// <summary>A float value.</summary>
    public static DialogueValue Float(float value) => new(DialogueValueType.Float, 0, value, null);

    /// <summary>A string value; null gives <see cref="None"/>.</summary>
    public static DialogueValue String(string? value) => value == null ? None : new(DialogueValueType.String, 0, 0, value);

    /// <summary>A bool value.</summary>
    public static implicit operator DialogueValue(bool value) => Bool(value);

    /// <summary>An int value.</summary>
    public static implicit operator DialogueValue(int value) => Int(value);

    /// <summary>A float value.</summary>
    public static implicit operator DialogueValue(float value) => Float(value);

    /// <summary>A string value (null gives none).</summary>
    public static implicit operator DialogueValue(string? value) => String(value);

    /// <summary>The value's truthiness (see the remarks on <see cref="DialogueValue"/>).</summary>
    public bool IsTruthy => Type switch
    {
        DialogueValueType.Bool or DialogueValueType.Int => _int != 0,
        DialogueValueType.Float => _float != 0,
        DialogueValueType.String => _string!.Length > 0,
        _ => false,
    };

    /// <summary>As a bool: a bool's value, else its truthiness.</summary>
    public bool AsBool => IsTruthy;

    /// <summary>As an int: an int, a float truncated toward zero, a bool as 1 or 0; 0 otherwise.</summary>
    public int AsInt => Type switch
    {
        DialogueValueType.Int or DialogueValueType.Bool => _int,
        DialogueValueType.Float => float.IsFinite(_float) ? (int)Math.Clamp(_float, int.MinValue, int.MaxValue) : 0,
        _ => 0,
    };

    /// <summary>As a float: a number, a bool as 1 or 0; 0 otherwise.</summary>
    public float AsFloat => Type switch
    {
        DialogueValueType.Int or DialogueValueType.Bool => _int,
        DialogueValueType.Float => _float,
        _ => 0,
    };

    /// <summary>The string of a string value, or null for any other type (no allocation).</summary>
    public string? AsString => _string;

    /// <summary>The value as text, with the invariant culture: <c>true</c>, <c>12</c>, <c>2.5</c>, the string, or "" for none. Allocates for non-strings.</summary>
    public override string ToString() => ToString(CultureInfo.InvariantCulture);

    /// <summary>The value as text, numbers formatted with <paramref name="culture"/>. Allocates for non-strings.</summary>
    public string ToString(IFormatProvider? culture) => Type switch
    {
        DialogueValueType.Bool => _int != 0 ? "true" : "false",
        DialogueValueType.Int => _int.ToString(culture),
        DialogueValueType.Float => _float.ToString(culture),
        DialogueValueType.String => _string!,
        _ => "",
    };

    /// <summary>The value as a literal of the expression language: <c>"text"</c> quoted and escaped, numbers invariant, floats with a decimal point.</summary>
    public string ToLiteral() => Type switch
    {
        DialogueValueType.String => Quote(_string!),
        DialogueValueType.Float => FloatText(_float),
        DialogueValueType.None => "none",
        _ => ToString(CultureInfo.InvariantCulture),
    };

    internal static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";

    internal static string FloatText(float f)
    {
        var text = f.ToString("R", CultureInfo.InvariantCulture);
        return text.IndexOfAny(['.', 'E', 'e', 'N', 'I']) >= 0 ? text : text + ".0";
    }

    /// <inheritdoc />
    public bool Equals(DialogueValue other)
    {
        if (Type == other.Type)
            return Type switch
            {
                DialogueValueType.None => true,
                DialogueValueType.Float => _float.Equals(other._float),
                DialogueValueType.String => string.Equals(_string, other._string, StringComparison.Ordinal),
                _ => _int == other._int,
            };
        return IsNumber && other.IsNumber && AsDouble == other.AsDouble;
    }

    internal double AsDouble => Type == DialogueValueType.Float ? _float : _int;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is DialogueValue v && Equals(v);

    /// <inheritdoc />
    public override int GetHashCode() => Type switch
    {
        DialogueValueType.None => 0,
        DialogueValueType.String => StringComparer.Ordinal.GetHashCode(_string!),
        DialogueValueType.Float => _float == MathF.Floor(_float) && MathF.Abs(_float) < int.MaxValue ? ((int)_float).GetHashCode() : _float.GetHashCode(),
        _ => _int.GetHashCode(),
    };

    /// <summary>Value equality (see the remarks on <see cref="DialogueValue"/>).</summary>
    public static bool operator ==(DialogueValue a, DialogueValue b) => a.Equals(b);

    /// <summary>Value inequality.</summary>
    public static bool operator !=(DialogueValue a, DialogueValue b) => !a.Equals(b);
}

/// <summary>Reads and writes <see cref="DialogueValue"/>s as plain JSON values (see the remarks on <see cref="DialogueValue"/>).</summary>
internal sealed class DialogueValueJsonConverter : JsonConverter<DialogueValue>
{
    public override bool HandleNull => true;

    public override DialogueValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null: return DialogueValue.None;
            case JsonTokenType.True: return DialogueValue.Bool(true);
            case JsonTokenType.False: return DialogueValue.Bool(false);
            case JsonTokenType.String: return DialogueValue.String(reader.GetString());
            case JsonTokenType.Number:
                var raw = reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan.ToArray();
                var isFloat = Array.IndexOf(raw, (byte)'.') >= 0 || Array.IndexOf(raw, (byte)'e') >= 0 || Array.IndexOf(raw, (byte)'E') >= 0;
                if (!isFloat && reader.TryGetInt32(out var i)) return DialogueValue.Int(i);
                return DialogueValue.Float(reader.GetSingle());
            default:
                throw new JsonException($"A dialogue value must be null, a bool, a number or a string, not {reader.TokenType}.");
        }
    }

    public override void Write(Utf8JsonWriter writer, DialogueValue value, JsonSerializerOptions options)
    {
        switch (value.Type)
        {
            case DialogueValueType.Bool: writer.WriteBooleanValue(value.AsBool); break;
            case DialogueValueType.Int: writer.WriteNumberValue(value.AsInt); break;
            case DialogueValueType.Float:
                if (float.IsFinite(value.AsFloat)) writer.WriteRawValue(DialogueValue.FloatText(value.AsFloat));
                else writer.WriteNullValue();
                break;
            case DialogueValueType.String: writer.WriteStringValue(value.AsString); break;
            default: writer.WriteNullValue(); break;
        }
    }
}
