namespace Yeti;

/// <summary>
/// The values a field may hold when it is edited in the inspector, and optionally the smaller range its slider covers.
/// With both ends finite (or a soft range) the inspector shows a slider; with one end, a number that stops there.
/// </summary>
/// <remarks>
/// <para>For components, scripts, data assets and the structs inside them, and for the properties of a package's settings
/// class, which the Packages panel shows as a form. It guides editing only: code can still write
/// any value, and nothing is clamped when a scene loads.</para>
/// <para>The numbers are in the unit the inspector shows (<see cref="UnitAttribute"/>): degrees for an angle stored in
/// radians. On a vector they limit each component.</para>
/// <code>
/// [Range(0, 100, SoftMax = 10), Unit(FieldUnit.MetersPerSecond)] public float Speed; // the slider ends at 10; up to 100 can be typed
/// [Range(0)] public int Coins;                                                       // no upper limit
/// </code>
/// </remarks>
/// <param name="min">The smallest value.</param>
/// <param name="max">The largest value; infinity (the default) for no limit.</param>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class RangeAttribute(double min, double max = double.PositiveInfinity) : Attribute
{
    /// <summary>The smallest value that can be entered; negative infinity for no limit.</summary>
    public double Min { get; } = min;

    /// <summary>The largest value that can be entered; infinity for no limit.</summary>
    public double Max { get; } = max;

    /// <summary>Where the slider starts, when that is above <see cref="Min"/>. Smaller values can still be typed.</summary>
    public double SoftMin { get; set; } = double.NaN;

    /// <summary>Where the slider ends, when that is below <see cref="Max"/>. Larger values can still be typed.</summary>
    public double SoftMax { get; set; } = double.NaN;
}

/// <summary>How much a number field changes at a time while it is dragged in the inspector; typed values aren't rounded to it.</summary>
/// <remarks>Dragging moves between multiples of the step, in the unit shown: <c>[Step(0.25f)]</c>, or <c>[Step(256)]</c> for a texture size.</remarks>
/// <param name="value">The step, above 0.</param>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class StepAttribute(double value) : Attribute
{
    /// <summary>The step, in the unit the inspector shows.</summary>
    public double Value { get; } = value > 0 && double.IsFinite(value)
        ? value
        : throw new ArgumentOutOfRangeException(nameof(value), value, "A step must be above 0.");
}

/// <summary>The unit a number field is shown and edited in, converted where it is stored in another one (<see cref="UnitAttribute"/>).</summary>
public enum FieldUnit
{
    /// <summary>A plain number.</summary>
    None,

    /// <summary>A distance in meters.</summary>
    Meters,

    /// <summary>A duration in seconds.</summary>
    Seconds,

    /// <summary>An angle stored in degrees.</summary>
    Degrees,

    /// <summary>An angle stored in radians, shown and edited in degrees.</summary>
    Radians,

    /// <summary>A speed in meters per second.</summary>
    MetersPerSecond,

    /// <summary>An acceleration in meters per second squared.</summary>
    MetersPerSecondSquared,

    /// <summary>A turning speed stored in degrees per second.</summary>
    DegreesPerSecond,

    /// <summary>A turning speed stored in radians per second, shown and edited in degrees per second.</summary>
    RadiansPerSecond,

    /// <summary>A mass in kilograms.</summary>
    Kilograms,

    /// <summary>A frequency in hertz (times per second).</summary>
    Hertz,

    /// <summary>A size in pixels.</summary>
    Pixels,

    /// <summary>A fraction stored as 0 to 1, shown and edited as 0 to 100 percent.</summary>
    Percent,
}

/// <summary>The unit of a number field, shown after its value in the inspector.</summary>
/// <remarks>
/// <code>
/// [Unit(FieldUnit.Radians), Range(0, 180)] public float ViewAngle; // stored in radians, edited as 0 to 180 degrees
/// [Unit("km", 0.001)] public float Range;                          // stored in meters, edited in kilometers
/// </code>
/// </remarks>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class UnitAttribute : Attribute
{
    /// <summary>One of the common units.</summary>
    public UnitAttribute(FieldUnit unit) => (Symbol, Scale) = unit switch
    {
        FieldUnit.Meters => ("m", 1),
        FieldUnit.Seconds => ("s", 1),
        FieldUnit.Degrees => ("°", 1),
        FieldUnit.Radians => ("°", 180 / Math.PI),
        FieldUnit.MetersPerSecond => ("m/s", 1),
        FieldUnit.MetersPerSecondSquared => ("m/s²", 1),
        FieldUnit.DegreesPerSecond => ("°/s", 1),
        FieldUnit.RadiansPerSecond => ("°/s", 180 / Math.PI),
        FieldUnit.Kilograms => ("kg", 1),
        FieldUnit.Hertz => ("Hz", 1),
        FieldUnit.Pixels => ("px", 1),
        FieldUnit.Percent => ("%", 100),
        _ => ("", 1.0),
    };

    /// <summary>Your own unit.</summary>
    /// <param name="symbol">What is shown after the number.</param>
    /// <param name="scale">The number shown for a stored 1 (0.001 for meters shown as kilometers). Not 0.</param>
    public UnitAttribute(string symbol, double scale = 1)
    {
        if (scale == 0 || !double.IsFinite(scale)) throw new ArgumentOutOfRangeException(nameof(scale), scale, "A unit's scale can't be 0.");
        Symbol = symbol ?? "";
        Scale = scale;
    }

    /// <summary>What is shown after the number.</summary>
    public string Symbol { get; }

    /// <summary>The number shown for a stored value of 1.</summary>
    public double Scale { get; }
}

/// <summary>
/// The help text of a field in the inspector. Without it the inspector shows the field's XML documentation summary, so
/// use it only where the two should differ.
/// </summary>
/// <remarks>
/// The documentation comes from the <c>.xml</c> file beside the assembly: set <c>GenerateDocumentationFile</c> in the
/// project for your own types. Without the file there is simply no text.
/// </remarks>
/// <param name="text">The text.</param>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class TooltipAttribute(string text) : Attribute
{
    /// <summary>The text.</summary>
    public string Text { get; } = text ?? "";
}

/// <summary>Starts a titled group in the inspector: the title is drawn above this field, and the fields after it follow under it.</summary>
/// <param name="title">The group's title.</param>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class HeaderAttribute(string title) : Attribute
{
    /// <summary>The group's title.</summary>
    public string Title { get; } = title ?? "";
}

/// <summary>
/// Shows a field in the inspector only while another field of the same type has one of the given values. A hidden field
/// keeps its value and is saved as usual. With several of these, all must hold.
/// </summary>
/// <remarks>
/// <code>
/// public bool Patrols;
/// [ShowIf(nameof(Patrols))] public float PatrolSpeed;
/// [ShowIf(nameof(Shape), ColliderShape.Sphere, ColliderShape.Capsule)] public float Radius;
/// </code>
/// </remarks>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = true)]
public sealed class ShowIfAttribute : Attribute
{
    /// <summary>Shows the field while <paramref name="field"/> is set: true, not zero, not empty, not null.</summary>
    public ShowIfAttribute(string field) : this(field, []) { }

    /// <summary>Shows the field while <paramref name="field"/> equals one of <paramref name="values"/>.</summary>
    /// <param name="field">The other field's name (<c>nameof</c>), in the same type.</param>
    /// <param name="values">The values, of that field's type.</param>
    public ShowIfAttribute(string field, params object[] values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        Field = field;
        Values = values ?? [];
    }

    /// <summary>The other field's name.</summary>
    public string Field { get; }

    /// <summary>The values it is shown for; empty for "is set".</summary>
    public IReadOnlyList<object> Values { get; }
}
