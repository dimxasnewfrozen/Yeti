using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>
/// How a field is shown: its range, unit, step, group title, condition and help, from the attributes in
/// <c>Yeti.Core</c> (<see cref="RangeAttribute"/> and its neighbours) and its XML documentation. Read once per field.
/// Numbers here are in the unit shown; <see cref="Scale"/> converts.
/// </summary>
internal sealed class FieldHints
{
    private static readonly ConcurrentDictionary<FieldInfo, FieldHints> Cache = new();
    private static readonly FieldHints None = new();

    private readonly MemberInfo? _member;
    private readonly string? _text;
    private readonly (FieldInfo Field, IReadOnlyList<object> Values)[] _conditions = [];
    private string? _tooltip;

    private FieldHints() { }

    private FieldHints(FieldInfo backing)
    {
        // A settings class has properties: their attributes and help are the property's, not its backing field's.
        var field = SettingsSchema.PropertyOf(backing) ?? (MemberInfo)backing;
        _member = field;
        CodeName = field.Name;
        if (field.GetCustomAttribute<UnitAttribute>() is { } unit) (Unit, Scale) = (unit.Symbol, unit.Scale);
        if (field.GetCustomAttribute<RangeAttribute>() is { } range)
        {
            (Min, Max) = (range.Min, range.Max);
            var low = double.IsNaN(range.SoftMin) ? Min : Math.Max(Min, range.SoftMin);
            var high = double.IsNaN(range.SoftMax) ? Max : Math.Min(Max, range.SoftMax);
            if (double.IsFinite(low) && double.IsFinite(high) && low < high) (SliderMin, SliderMax) = (low, high);
        }
        Step = field.GetCustomAttribute<StepAttribute>()?.Value ?? 0;
        Header = field.GetCustomAttribute<HeaderAttribute>()?.Title;
        _text = field.GetCustomAttribute<TooltipAttribute>()?.Text;
        var conditions = new List<(FieldInfo, IReadOnlyList<object>)>();
        foreach (var condition in field.GetCustomAttributes<ShowIfAttribute>())
            if (Other(field.DeclaringType, condition.Field) is { } other) conditions.Add((other, condition.Values)); // a misspelled name: always shown
        _conditions = [.. conditions];
    }

    /// <summary>The hints of <paramref name="field"/> (null: a value without a field, which has none).</summary>
    public static FieldHints For(FieldInfo? field) => field == null ? None : Cache.GetOrAdd(field, static f => new FieldHints(f));

    /// <summary>The field's name in code, for its tooltip (the label shows <see cref="FieldNames.Readable"/>); null for a value without a field.</summary>
    public string? CodeName { get; }

    /// <summary>The hard limits; infinite where there is none.</summary>
    public double Min { get; } = double.NegativeInfinity;

    /// <inheritdoc cref="Min"/>
    public double Max { get; } = double.PositiveInfinity;

    /// <summary>The slider's ends, with <see cref="HasSlider"/>.</summary>
    public double SliderMin { get; }

    /// <inheritdoc cref="SliderMin"/>
    public double SliderMax { get; }

    public bool HasSlider => SliderMin < SliderMax;

    /// <summary>The drag step, or 0.</summary>
    public double Step { get; }

    /// <summary>What follows the number, or empty.</summary>
    public string Unit { get; } = "";

    /// <summary>The number shown for a stored 1.</summary>
    public double Scale { get; } = 1;

    /// <summary>The title of the group this field starts, or null.</summary>
    public string? Header { get; }

    /// <summary>The stored value as shown.</summary>
    public float ToShown(float stored) => Scale == 1 ? stored : (float)(stored * Scale);

    /// <summary>A shown value as stored, within the limits.</summary>
    public float ToStored(float shown)
    {
        var clamped = double.IsNaN(shown) ? shown : Math.Clamp(shown, Min, Max);
        return (float)(Scale == 1 ? clamped : clamped / Scale);
    }

    /// <summary>Whether the field shows, given the struct or object it is in (<see cref="ShowIfAttribute"/>).</summary>
    public bool IsShown(object container)
    {
        foreach (var (field, values) in _conditions)
        {
            var value = field.GetValue(container);
            if (values.Count == 0 ? !IsSet(value) : !IsOneOf(value, values)) return false;
        }
        return true;
    }

    /// <summary>The help text with the limits under it; empty if there is nothing to say. Built when first asked for (on hover).</summary>
    public string Tooltip => _tooltip ??= BuildTooltip();

    private string BuildTooltip()
    {
        var text = _text ?? (_member != null ? XmlDocs.Summary(_member) : null) ?? "";
        var limits = (double.IsFinite(Min), double.IsFinite(Max)) switch
        {
            (true, true) => $"{Number(Min)} to {Number(Max)}",
            (true, false) => $"{Number(Min)} or more",
            (false, true) => $"{Number(Max)} or less",
            _ => "",
        };
        if (limits.Length > 0 && Unit.Length > 0) limits += Unit[0] is '°' or '%' ? Unit : " " + Unit;
        return text.Length > 0 && limits.Length > 0 ? text + "\n" + limits : text + limits;
    }

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static FieldInfo? Other(Type? type, string name)
    {
        for (; type != null; type = type.BaseType)
            if (type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly) is { } f) return f;
            else if (type.GetField($"<{name}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly) is { } property) return property;
        return null;
    }

    private static bool IsSet(object? value) => value switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        System.Collections.ICollection c => c.Count > 0,
        ValueType v => !v.Equals(FieldEditor.ZeroOf(v.GetType())),
        _ => true,
    };

    private static bool IsOneOf(object? value, IReadOnlyList<object> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (Equals(value, values[i])) return true;
            // [ShowIf("Count", 2)] on a byte or float field: compare as numbers.
            if (value is IConvertible and not (string or bool or char) && values[i] is IConvertible and not (string or bool or char)
                && Convert.ToDouble(value, CultureInfo.InvariantCulture) == Convert.ToDouble(values[i], CultureInfo.InvariantCulture)) return true;
        }
        return false;
    }
}
