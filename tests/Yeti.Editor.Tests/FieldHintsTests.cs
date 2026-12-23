using System.Reflection;
using Yeti.Graphics;
using Yeti.Physics2D;
using Yeti.Physics3D;
using Yeti.Transforms;

namespace Yeti.Editor.Tests;

/// <summary>What a field's attributes and its XML documentation give the inspector.</summary>
public sealed class FieldHintsTests
{
    public enum Form { Box, Ball }

    public struct Sample
    {
        [Range(0, 100, SoftMax = 10), Unit(FieldUnit.MetersPerSecond), Tooltip("How fast.")]
        public float Speed;

        [Range(0, 180), Unit(FieldUnit.Radians)]
        public float Angle;

        [Range(0), Header("Money")]
        public int Coins;

        public Form Form;

        [ShowIf(nameof(Form), FieldHintsTests.Form.Ball)]
        public float Radius;

        public bool Patrols;

        [ShowIf(nameof(Patrols)), ShowIf(nameof(Coins))]
        public float PatrolSpeed;

        [ShowIf("Mispelled")]
        public float Typo;

        [Unit(FieldUnit.Percent)]
        public float Share;
    }

    private static FieldHints Of<T>(string field) => FieldHints.For(typeof(T).GetField(field, BindingFlags.Public | BindingFlags.Instance)!);

    [Fact]
    public void Ranges_units_titles_and_help()
    {
        var speed = Of<Sample>(nameof(Sample.Speed));
        Assert.True(speed.HasSlider);
        Assert.Equal((0.0, 10.0, 100.0), (speed.SliderMin, speed.SliderMax, speed.Max));
        Assert.Equal(100f, speed.ToStored(150f)); // typed past the hard limit
        Assert.Equal(50f, speed.ToStored(50f));   // past the slider's end is fine
        Assert.Equal("How fast.\n0 to 100 m/s", speed.Tooltip);

        var coins = Of<Sample>(nameof(Sample.Coins));
        Assert.False(coins.HasSlider);
        Assert.Equal(("Money", "0 or more"), (coins.Header, coins.Tooltip));
        Assert.Equal("", FieldHints.For(null).Tooltip);
    }

    [Fact]
    public void Radians_are_edited_in_degrees()
    {
        var angle = Of<Sample>(nameof(Sample.Angle));
        Assert.Equal(90f, angle.ToShown(MathF.PI / 2), 3);
        Assert.Equal(MathF.PI, angle.ToStored(200f), 5); // the range is in degrees too
        Assert.Equal("°", angle.Unit);
        Assert.Equal("°", Of<Transform2D>(nameof(Transform2D.Rotation)).Unit);
        Assert.Equal(25f, Of<Sample>(nameof(Sample.Share)).ToShown(0.25f));
    }

    [Fact]
    public void Conditions_follow_the_other_fields()
    {
        var radius = Of<Sample>(nameof(Sample.Radius));
        Assert.False(radius.IsShown(new Sample()));
        Assert.True(radius.IsShown(new Sample { Form = Form.Ball }));
        var patrol = Of<Sample>(nameof(Sample.PatrolSpeed));
        Assert.False(patrol.IsShown(new Sample { Patrols = true }));
        Assert.True(patrol.IsShown(new Sample { Patrols = true, Coins = 1 }));
        Assert.True(Of<Sample>(nameof(Sample.Typo)).IsShown(new Sample()));
    }

    [Fact]
    public void The_engines_degree_fields_kept_their_sliders()
    {
        foreach (var (hints, max) in new[]
                 {
                     (Of<CharacterController3D>(nameof(CharacterController3D.SlopeLimit)), 90.0),
                     (Of<CharacterController2D>(nameof(CharacterController2D.SlopeLimit)), 90.0),
                     (Of<LookAtIK>(nameof(LookAtIK.MaxAngle)), 180.0),
                 })
            Assert.Equal((0.0, max, "°"), (hints.SliderMin, hints.SliderMax, hints.Unit));
    }

    /// <summary>Every default the engine gives a field is inside the range it declares, so a reset never lands outside.</summary>
    [Fact]
    public void Engine_defaults_are_within_their_ranges()
    {
        var checkedFields = 0;
        var outside = new List<string>();
        foreach (var assembly in new[] { typeof(Transform3D).Assembly, typeof(SceneLook).Assembly, typeof(Collider2D).Assembly, typeof(Collider3D).Assembly })
            foreach (var type in assembly.GetTypes())
            {
                if (type.ContainsGenericParameters || !type.IsValueType) continue;
                object? box = null;
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!field.IsDefined(typeof(RangeAttribute), false)) continue;
                    box ??= Activator.CreateInstance(type)!;
                    var hints = FieldHints.For(field);
                    var value = field.GetValue(box) switch { float f => (double)hints.ToShown(f), int i => i, _ => double.NaN };
                    if (double.IsNaN(value)) continue;
                    // A struct without a constructor starts at zero, which "at least 1" fields read as unset.
                    if (value == 0 && type.GetConstructor(Type.EmptyTypes) == null) continue;
                    if (!(value >= hints.Min - 1e-4 && value <= hints.Max + 1e-4)) outside.Add($"{type.Name}.{field.Name} starts at {value}, outside {hints.Min}..{hints.Max}");
                    checkedFields++;
                }
            }
        Assert.Empty(outside);
        Assert.True(checkedFields > 100, $"only {checkedFields} fields have a range");
    }

    [Fact]
    public void Help_comes_from_the_xml_documentation()
    {
        Assert.StartsWith("Vertical field of view in degrees, for Perspective.", Of<Camera3D>(nameof(Camera3D.FieldOfView)).Tooltip);
        Assert.Contains("Makes an entity a 3D camera.", XmlDocs.Summary(typeof(Camera3D)));
        Assert.Contains("orthographic", XmlDocs.Summary(typeof(Camera3D).GetField(nameof(Camera3D.Projection))!));
        Assert.Null(XmlDocs.Summary(typeof(string))); // no file: no text, no error
    }

    [Fact]
    public void Documentation_text_is_plain()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir["a.xml"], """
            <doc><members>
            <member name="F:A.B"><summary>
              The <see cref="P:X.Y.Speed"/> of
              <c>this</c>, or <see langword="null"/>, by <paramref name="who"/>.
              <para>Second.</para>
            </summary><remarks>no</remarks></member>
            <member name="M:A.C(System.Int32)"><summary>method</summary></member>
            <member name="T:A"><summary>Type</summary></member>
            <broken
            """);
        var docs = XmlDocs.Read(dir["a.xml"]);
        Assert.Equal("The Speed of this, or null, by who.\nSecond.", docs["F:A.B"]);
        Assert.Equal(["F:A.B", "T:A"], docs.Keys.Order()); // what came before the damage is kept
    }

    [Theory]
    [InlineData(300, 256, 256)]
    [InlineData(0.13, 0.05, 0.15)]
    [InlineData(1.234, 0, 1.234)]
    public void Steps_round_to_multiples(double value, double step, double expected) => Assert.Equal(expected, Ui.Snap(value, step), 6);

    [Fact]
    public void Numbers_show_their_unit()
    {
        Assert.Equal("%.1f m", Ui.NumberFormat(4.2f, "m"));
        Assert.Equal("%.0f°", Ui.NumberFormat(90f, "°"));
        Assert.Equal("%.0f%%", Ui.NumberFormat(40f, "%"));
    }

    /// <summary>The script in docs/guides/scripts-and-data-assets.md, "How fields look in the Inspector".</summary>
    public sealed class Guard : Scripting.Script
    {
        /// <summary>How fast the guard walks its route.</summary>
        [Header("Movement"), Range(0, 20, SoftMax = 5), Unit(FieldUnit.MetersPerSecond)]
        public float WalkSpeed = 2;

        /// <summary>Whether it runs when it sees someone.</summary>
        public bool Chases = true;

        /// <summary>How fast it runs then.</summary>
        [ShowIf(nameof(Chases)), Range(0), Unit(FieldUnit.MetersPerSecond)]
        public float RunSpeed = 5;

        /// <summary>How wide it sees. The code gets radians; the Inspector shows 0 to 180 degrees.</summary>
        [Header("Senses"), Unit(FieldUnit.Radians), Range(0, 180)]
        public float ViewAngle = 1.5f;
    }

    [Fact]
    public void The_guides_example()
    {
        Assert.Equal("How fast the guard walks its route.\n0 to 20 m/s", Of<Guard>(nameof(Guard.WalkSpeed)).Tooltip);
        Assert.False(Of<Guard>(nameof(Guard.RunSpeed)).IsShown(new Guard { Chases = false }));
        Assert.EndsWith("0 to 180°", Of<Guard>(nameof(Guard.ViewAngle)).Tooltip);
    }
}
