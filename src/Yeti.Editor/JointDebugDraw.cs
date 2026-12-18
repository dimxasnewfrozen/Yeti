using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>The joint types the debug drawing tells apart (the 2D and 3D physics enums' names).</summary>
internal enum JointKind { Other, Revolute, Prismatic, Wheel, Distance, Hinge, SwingTwist, Slider }

/// <summary>The editor's copy of a 2D physics joint debug shape (<c>Yeti.Physics2D.JointDebugShape2D</c>): pixels and radians.</summary>
internal struct JointLines2D
{
    public JointKind Kind;
    public Vector2 AnchorA, AnchorB, Axis;
    public bool LimitEnabled;
    public float Lower, Upper, ZeroAngle, Angle, Length;
}

/// <summary>The editor's copy of a 3D physics joint debug shape (<c>Yeti.Physics3D.JointDebugShape3D</c>): meters and radians.</summary>
internal struct JointLines3D
{
    public JointKind Kind;
    public Vector3 AnchorA, AnchorB, AxisA, AxisB, ZeroDirection;
    public float Angle;
    public bool LimitEnabled;
    public float Lower, Upper, MaxSwingAngle, Length;
}

/// <summary>
/// View &gt; Physics &gt; Joints: draws every acting joint of the app's 2D and 3D physics worlds through <see cref="Draw"/>.
/// The editor doesn't reference the physics packages, so it finds <c>PhysicsWorld2D</c>/<c>PhysicsWorld3D</c> by type
/// name (as it finds Net) and binds their <c>GetJointDebugShapes</c> once, with compiled expressions: per frame it reuses
/// one list and copies each shape into an editor struct, without reflection or boxing.
/// </summary>
internal sealed class JointDebugDraw
{
    private const int ArcSegments = 16;
    private readonly Bridge<JointLines2D>? _2d;
    private readonly Bridge<JointLines3D>? _3d;

    private JointDebugDraw(Bridge<JointLines2D>? b2, Bridge<JointLines3D>? b3)
    {
        _2d = b2;
        _3d = b3;
    }

    /// <summary>Binds to the app's physics worlds, or null when it has neither.</summary>
    public static JointDebugDraw? TryCreate(Resources resources)
    {
        var b2 = Bridge<JointLines2D>.TryCreate(resources, "Yeti.Physics2D.PhysicsWorld2D, Yeti.Physics2D", "Yeti.Physics2D.JointDebugShape2D, Yeti.Physics2D");
        var b3 = Bridge<JointLines3D>.TryCreate(resources, "Yeti.Physics3D.PhysicsWorld3D, Yeti.Physics3D", "Yeti.Physics3D.JointDebugShape3D, Yeti.Physics3D");
        return b2 == null && b3 == null ? null : new JointDebugDraw(b2, b3);
    }

    /// <summary>Records this frame's joint shapes (call in <see cref="Phase.Update"/>). Returns how many joints it drew.</summary>
    public int Record(Draw draw, Color color)
    {
        var n = 0;
        if (_2d != null)
        {
            var count = _2d.Fill();
            for (var i = 0; i < count; i++) Draw2D(draw, _2d.Read(i), color);
            n += count;
        }
        if (_3d != null)
        {
            var count = _3d.Fill();
            for (var i = 0; i < count; i++) Draw3D(draw, _3d.Read(i), color);
            n += count;
        }
        return n;
    }

    /// <summary>One 2D joint: anchors and the line between them, then its limits (see the physics docs' suggested drawing).</summary>
    internal static void Draw2D(DrawList draw, in JointLines2D s, Color color)
    {
        const float dot = 3f, radius = 18f;
        draw.Line(s.AnchorB, s.AnchorA, color);
        draw.Circle(s.AnchorA, dot, color);
        draw.CircleOutline(s.AnchorB, dot, color);
        switch (s.Kind)
        {
            case JointKind.Revolute when s.LimitEnabled:
                var previous = s.AnchorB + Direction(s.ZeroAngle + s.Lower) * radius;
                for (var k = 1; k <= ArcSegments; k++)
                {
                    var next = s.AnchorB + Direction(s.ZeroAngle + s.Lower + (s.Upper - s.Lower) * k / ArcSegments) * radius;
                    draw.Line(previous, next, color);
                    previous = next;
                }
                draw.Line(s.AnchorB, s.AnchorB + Direction(s.ZeroAngle + s.Angle) * radius * 1.4f, color, 2f);
                break;
            case JointKind.Prismatic or JointKind.Wheel:
                var (lo, hi) = s.LimitEnabled ? (s.Lower, s.Upper) : (-10_000f, 10_000f);
                draw.Line(s.AnchorB + s.Axis * lo, s.AnchorB + s.Axis * hi, color);
                if (!s.LimitEnabled) break;
                var across = new Vector2(-s.Axis.Y, s.Axis.X) * dot * 2;
                draw.Line(s.AnchorB + s.Axis * lo - across, s.AnchorB + s.Axis * lo + across, color);
                draw.Line(s.AnchorB + s.Axis * hi - across, s.AnchorB + s.Axis * hi + across, color);
                break;
            case JointKind.Distance when s.LimitEnabled:
                if (s.Lower > 0) draw.CircleOutline(s.AnchorB, s.Lower, color);
                if (s.Upper > 0 && float.IsFinite(s.Upper)) draw.CircleOutline(s.AnchorB, s.Upper, color);
                break;
        }
    }

    /// <summary>One 3D joint: anchors and the line between them, axes, then its limits.</summary>
    internal static void Draw3D(Draw draw, in JointLines3D s, Color color)
    {
        const float dot = 0.04f, axis = 0.5f, radius = 0.35f;
        draw.Line3D(s.AnchorB, s.AnchorA, color);
        draw.Sphere(s.AnchorA, dot, color);
        draw.SphereWire(s.AnchorB, dot, color);
        switch (s.Kind)
        {
            case JointKind.Hinge or JointKind.SwingTwist:
                draw.Line3D(s.AnchorA, s.AnchorA + s.AxisA * axis, color);
                draw.Line3D(s.AnchorB, s.AnchorB + s.AxisB * axis, color);
                if (s.LimitEnabled)
                {
                    var previous = s.AnchorB + Around(s, s.Lower) * radius;
                    for (var k = 1; k <= ArcSegments; k++)
                    {
                        var next = s.AnchorB + Around(s, s.Lower + (s.Upper - s.Lower) * k / ArcSegments) * radius;
                        draw.Line3D(previous, next, color);
                        previous = next;
                    }
                }
                draw.Line3D(s.AnchorB, s.AnchorB + Around(s, s.Angle) * radius * 1.4f, color);
                if (s.Kind == JointKind.SwingTwist && s.MaxSwingAngle > 0) Cone(draw, s, color, axis);
                break;
            case JointKind.Slider:
                var (lo, hi) = s.LimitEnabled ? (s.Lower, s.Upper) : (-100f, 100f);
                draw.Line3D(s.AnchorB + s.AxisB * lo, s.AnchorB + s.AxisB * hi, color);
                break;
            case JointKind.Distance when s.LimitEnabled:
                if (s.Lower > 0) draw.SphereWire(s.AnchorB, s.Lower, color);
                if (s.Upper > 0 && float.IsFinite(s.Upper)) draw.SphereWire(s.AnchorB, s.Upper, color);
                break;
        }
    }

    /// <summary>The swing cone: 8 edges around <c>AxisB</c> at the swing limit, and the ring joining their ends.</summary>
    private static void Cone(Draw draw, in JointLines3D s, Color color, float length)
    {
        var (sin, cos) = MathF.SinCos(MathF.Min(s.MaxSwingAngle, MathF.PI));
        Vector3 first = default, previous = default;
        for (var k = 0; k <= 8; k++)
        {
            var side = Around(s, k * MathF.Tau / 8);
            var end = s.AnchorB + (s.AxisB * cos + side * sin) * length;
            if (k < 8) draw.Line3D(s.AnchorB, end, color);
            if (k > 0) draw.Line3D(previous, k == 8 ? first : end, color);
            else first = end;
            previous = end;
        }
    }

    private static Vector2 Direction(float angle)
    {
        var (sin, cos) = MathF.SinCos(angle);
        return new Vector2(cos, sin);
    }

    /// <summary><c>ZeroDirection</c> turned by <paramref name="angle"/> about <c>AxisB</c> (right-handed).</summary>
    internal static Vector3 Around(in JointLines3D s, float angle)
    {
        var (sin, cos) = MathF.SinCos(angle);
        return s.ZeroDirection * cos + Vector3.Cross(s.AxisB, s.ZeroDirection) * sin;
    }

    /// <summary>
    /// Binds one physics world's <c>GetJointDebugShapes(List&lt;TShape&gt;)</c> and a reader that copies list item
    /// <c>i</c> into <typeparamref name="TOut"/>: fields by name, and <c>Kind</c> from the shape's <c>Type</c> enum by name.
    /// </summary>
    private sealed class Bridge<TOut>(object world, object list, Func<object, object, int> fill, Func<object, int, TOut> read) where TOut : struct
    {
        public int Fill() => fill(world, list);

        public TOut Read(int index) => read(list, index);

        public static Bridge<TOut>? TryCreate(Resources resources, string worldTypeName, string shapeTypeName)
        {
            if (Type.GetType(worldTypeName, throwOnError: false) is not { } worldType
                || Type.GetType(shapeTypeName, throwOnError: false) is not { } shapeType) return null;
            var tryGet = typeof(Resources).GetMethods().FirstOrDefault(m => m.Name == nameof(Resources.Contains) && m.IsGenericMethod);
            if (tryGet == null || !(bool)tryGet.MakeGenericMethod(worldType).Invoke(resources, null)!) return null;
            var world = typeof(Resources).GetMethod(nameof(Resources.Get))!.MakeGenericMethod(worldType).Invoke(resources, null)!;
            var listType = typeof(List<>).MakeGenericType(shapeType);
            var method = worldType.GetMethod("GetJointDebugShapes", [listType]);
            if (method == null) return null;

            // (world, list) => ((PhysicsWorld)world).GetJointDebugShapes((List<TShape>)list)
            var w = Expression.Parameter(typeof(object), "world");
            var l = Expression.Parameter(typeof(object), "list");
            var fill = Expression.Lambda<Func<object, object, int>>(
                Expression.Call(Expression.Convert(w, worldType), method, Expression.Convert(l, listType)), w, l).Compile();

            // (list, i) => { var s = ((List<TShape>)list)[i]; return new TOut { Kind = kinds[(int)s.Type], Field = s.Field, ... }; }
            var i = Expression.Parameter(typeof(int), "i");
            var item = Expression.Variable(shapeType, "s");
            var bindings = new List<MemberBinding>();
            foreach (var field in typeof(TOut).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (field.Name == nameof(JointLines2D.Kind))
                {
                    if (shapeType.GetField("Type") is not { FieldType.IsEnum: true } typeField) continue;
                    var kinds = KindTable(typeField.FieldType);
                    var index = Expression.Convert(Expression.Field(item, typeField), typeof(int));
                    var inRange = Expression.AndAlso(Expression.GreaterThanOrEqual(index, Expression.Constant(0)),
                        Expression.LessThan(index, Expression.Constant(kinds.Length)));
                    bindings.Add(Expression.Bind(field, Expression.Condition(inRange,
                        Expression.ArrayIndex(Expression.Constant(kinds), index), Expression.Constant(JointKind.Other))));
                }
                else if (shapeType.GetField(field.Name) is { } source && source.FieldType == field.FieldType)
                    bindings.Add(Expression.Bind(field, Expression.Field(item, source)));
            }
            var body = Expression.Block([item],
                Expression.Assign(item, Expression.Property(Expression.Convert(l, listType), "Item", i)),
                Expression.MemberInit(Expression.New(typeof(TOut)), bindings));
            var read = Expression.Lambda<Func<object, int, TOut>>(body, l, i).Compile();
            return new Bridge<TOut>(world, Activator.CreateInstance(listType)!, fill, read);
        }

        /// <summary>The physics enum's values (as ints) to <see cref="JointKind"/>, by name.</summary>
        private static JointKind[] KindTable(Type enumType)
        {
            var values = Enum.GetValues(enumType);
            var max = 0;
            foreach (var v in values) max = Math.Max(max, Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture));
            var table = new JointKind[Math.Min(max + 1, 1024)];
            foreach (var v in values)
            {
                var n = Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture);
                if (n >= 0 && n < table.Length && Enum.TryParse<JointKind>(Enum.GetName(enumType, v), out var kind)) table[n] = kind;
            }
            return table;
        }
    }
}
