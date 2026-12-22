using System.Numerics;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>The editor's copy of a <c>Yeti.Physics3D.CharacterController3D</c> (meters).</summary>
internal struct ControllerView3D
{
    public int Shape; // 0 capsule, 1 box
    public float Radius, Height;
    public Vector3 Size, Offset, Up;
    public float StepHeight, SnapToGround;
}

/// <summary>The editor's copy of a <c>Yeti.Physics3D.CharacterControllerState3D</c>.</summary>
internal struct ControllerStateView3D
{
    public bool IsGrounded;
    public Vector3 GroundNormal, GroundPoint;
}

/// <summary>The editor's copy of a <c>Yeti.Physics3D.ControllerHit3D</c>.</summary>
internal struct ControllerHitView3D
{
    public Entity Self;
    public Vector3 Point, Normal;
}

/// <summary>The editor's copy of a <c>Yeti.Physics2D.CharacterController2D</c> (pixels).</summary>
internal struct ControllerView2D
{
    public int Shape; // 0 capsule, 1 box
    public Vector2 Size, Offset, Up;
    public float StepHeight, SnapToGround;
}

/// <summary>The editor's copy of a <c>Yeti.Physics2D.CharacterControllerState2D</c>.</summary>
internal struct ControllerStateView2D
{
    public bool IsGrounded;
    public Vector2 GroundNormal, GroundPoint;
}

/// <summary>The editor's copy of a <c>Yeti.Physics2D.ControllerHit2D</c>.</summary>
internal struct ControllerHitView2D
{
    public Entity Self;
    public Vector2 Point, Normal;
}

/// <summary>The colours of the controller gizmos (see <see cref="EditorColors"/>).</summary>
internal readonly record struct ControllerColors(Color Shape, Color Step, Color Snap, Color Ground, Color Hit);

/// <summary>
/// Character controller gizmos, 2D and 3D: the shape at the entity's position plus <c>Offset</c>, oriented to
/// <c>Up</c>; the <c>StepHeight</c> and <c>SnapToGround</c> bands at its feet; <c>GroundNormal</c> at
/// <c>GroundPoint</c>; and the normals of recent <c>ControllerHits</c>. Drawn for selected controllers, and for all of
/// them with View &gt; Physics &gt; Controllers. The editor doesn't reference the physics packages: the types are found
/// by name and read through compiled copies into the editor's mirror structs (no reflection or boxing per frame).
/// </summary>
/// <remarks>
/// A physics world only keeps the hits of the last <c>Move</c>, so the editor samples them once per frame into a short
/// history: with several controllers, only the one moved last in a frame shows its hits for that frame.
/// </remarks>
internal sealed class ControllerDebugDraw
{
    /// <summary>How long a hit normal stays drawn, in seconds.</summary>
    public const double HitLifetime = 0.5;
    private const int Segments = 16;
    private readonly IBridge? _3d, _2d;
    private readonly List<(Vector3 A, Vector3 B)> _lines3 = [];
    private readonly List<(Vector2 A, Vector2 B)> _lines2 = [];

    private ControllerDebugDraw(IBridge? b3, IBridge? b2)
    {
        _3d = b3;
        _2d = b2;
    }

    /// <summary>Binds to the app's physics worlds' controllers, or null when it has neither physics package.</summary>
    public static ControllerDebugDraw? TryCreate(App app)
    {
        var b3 = Bind(app, "Yeti.Physics3D", "3D", typeof(Bridge3D<,,>));
        var b2 = Bind(app, "Yeti.Physics2D", "2D", typeof(Bridge2D<,,>));
        return b3 == null && b2 == null ? null : new ControllerDebugDraw(b3, b2);
    }

    private static IBridge? Bind(App app, string package, string dim, Type bridge)
    {
        var ctrl = OptionalTypes.Find($"{package}.CharacterController{dim}, {package}");
        var state = OptionalTypes.Find($"{package}.CharacterControllerState{dim}, {package}");
        var hit = OptionalTypes.Find($"{package}.ControllerHit{dim}, {package}");
        var worldType = OptionalTypes.Find($"{package}.PhysicsWorld{dim}, {package}");
        if (ctrl == null || state == null || hit == null || worldType == null) return null;
        if (OptionalTypes.Resource(app.Resources, worldType) is not { } world) return null;
        return (IBridge)Activator.CreateInstance(bridge.MakeGenericType(ctrl, state, hit), app.World, world)!;
    }

    /// <summary>
    /// Records the gizmos of the selected controllers (or of every controller with <paramref name="all"/>) into
    /// <paramref name="draw"/>; call in <see cref="Phase.Update"/>. <paramref name="now"/> ages the hit history.
    /// Returns how many controllers it drew.
    /// </summary>
    public int Record(Draw draw, IReadOnlyList<Entity> selection, bool all, double now, in ControllerColors colors)
    {
        var n = 0;
        if (_3d != null) n += _3d.Record(this, draw, selection, all, now, colors);
        if (_2d != null) n += _2d.Record(this, draw, selection, all, now, colors);
        return n;
    }

    // ---------------------------------------------------------------- geometry (pure; tested)

    /// <summary>The shape's centre: the entity position plus <c>Offset</c>.</summary>
    public static Vector3 Center(Vector3 position, in ControllerView3D c) => position + c.Offset;

    /// <summary>The normalized up (+Y when <c>Up</c> is zero).</summary>
    public static Vector3 UpOf(in ControllerView3D c) => c.Up.LengthSquared() > 1e-8f ? Vector3.Normalize(c.Up) : Vector3.UnitY;

    /// <summary>The normalized up (screen-up, (0, -1), when <c>Up</c> is zero).</summary>
    public static Vector2 UpOf(in ControllerView2D c) => c.Up.LengthSquared() > 1e-8f ? Vector2.Normalize(c.Up) : new Vector2(0, -1);

    /// <summary>The shape's extent along up: the capsule's height (at least twice the radius) or the box's Y size.</summary>
    public static float HeightOf(in ControllerView3D c) => c.Shape == 0 ? MathF.Max(c.Height, 2 * c.Radius) : c.Size.Y;

    /// <summary>The bottom point of the shape: the centre minus half the height along up (where the bands start).</summary>
    public static Vector3 Feet(Vector3 position, in ControllerView3D c) => Center(position, c) - UpOf(c) * (HeightOf(c) / 2);

    /// <summary>The bottom point of a 2D shape.</summary>
    public static Vector2 Feet(Vector2 position, in ControllerView2D c) => position + c.Offset - UpOf(c) * (c.Size.Y / 2);

    /// <summary>The radius of the 3D bands: the capsule radius or half the box's larger side.</summary>
    public static float BandRadius(in ControllerView3D c) => c.Shape == 0 ? c.Radius : MathF.Max(c.Size.X, c.Size.Z) / 2;

    /// <summary>Two unit vectors perpendicular to <paramref name="up"/> and each other.</summary>
    public static (Vector3 X, Vector3 Z) Basis(Vector3 up)
    {
        var reference = MathF.Abs(up.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
        var x = Vector3.Normalize(Vector3.Cross(reference, up));
        return (x, Vector3.Cross(up, x));
    }

    /// <summary>The rotation that takes +Y to <paramref name="up"/> (for the box).</summary>
    public static Quaternion FromUp(Vector3 up)
    {
        var d = Vector3.Dot(Vector3.UnitY, up);
        if (d > 0.9999f) return Quaternion.Identity;
        if (d < -0.9999f) return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        var axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, up));
        return Quaternion.CreateFromAxisAngle(axis, MathF.Acos(Math.Clamp(d, -1f, 1f)));
    }

    /// <summary>A ring of <see cref="Segments"/> lines around <paramref name="up"/> at <paramref name="center"/>.</summary>
    public static void Ring(List<(Vector3, Vector3)> lines, Vector3 center, Vector3 up, float radius)
    {
        var (x, z) = Basis(up);
        var previous = center + x * radius;
        for (var k = 1; k <= Segments; k++)
        {
            var (sin, cos) = MathF.SinCos(k * MathF.Tau / Segments);
            var next = center + (x * cos + z * sin) * radius;
            lines.Add((previous, next));
            previous = next;
        }
    }

    /// <summary>
    /// A capsule's wireframe along <paramref name="up"/>: rings at both cap centres, 4 side lines, and two half circles
    /// over each cap. Adds <c>2 * 16 + 4 + 4 * 8</c> lines.
    /// </summary>
    public static void Capsule(List<(Vector3, Vector3)> lines, Vector3 center, Vector3 up, float radius, float height)
    {
        var half = MathF.Max(height / 2 - radius, 0f);
        var top = center + up * half;
        var bottom = center - up * half;
        Ring(lines, top, up, radius);
        Ring(lines, bottom, up, radius);
        var (x, z) = Basis(up);
        foreach (var side in (ReadOnlySpan<Vector3>)[x, -x, z, -z]) lines.Add((top + side * radius, bottom + side * radius));
        foreach (var side in (ReadOnlySpan<Vector3>)[x, z])
        {
            Arc(lines, top, side, up, radius);
            Arc(lines, bottom, side, -up, radius);
        }
    }

    // A half circle from -side to +side through `bulge`, around `center`.
    private static void Arc(List<(Vector3, Vector3)> lines, Vector3 center, Vector3 side, Vector3 bulge, float radius)
    {
        const int n = Segments / 2;
        var previous = center - side * radius;
        for (var k = 1; k <= n; k++)
        {
            var (sin, cos) = MathF.SinCos(MathF.PI - k * MathF.PI / n);
            var next = center + (side * cos + bulge * sin) * radius;
            lines.Add((previous, next));
            previous = next;
        }
    }

    /// <summary>A 2D capsule outline fitting a <paramref name="size"/> box (width x height along <paramref name="up"/>).</summary>
    public static void Capsule2D(List<(Vector2, Vector2)> lines, Vector2 center, Vector2 up, Vector2 size)
    {
        var radius = MathF.Min(size.X, size.Y) / 2;
        var half = MathF.Max(size.Y / 2 - radius, 0f);
        var right = new Vector2(-up.Y, up.X);
        var top = center + up * half;
        var bottom = center - up * half;
        lines.Add((top + right * radius, bottom + right * radius));
        lines.Add((top - right * radius, bottom - right * radius));
        Arc2D(lines, top, right, up, radius);
        Arc2D(lines, bottom, right, -up, radius);
    }

    private static void Arc2D(List<(Vector2, Vector2)> lines, Vector2 center, Vector2 side, Vector2 bulge, float radius)
    {
        const int n = Segments / 2;
        var previous = center - side * radius;
        for (var k = 1; k <= n; k++)
        {
            var (sin, cos) = MathF.SinCos(MathF.PI - k * MathF.PI / n);
            var next = center + (side * cos + bulge * sin) * radius;
            lines.Add((previous, next));
            previous = next;
        }
    }

    /// <summary>A 2D box outline of <paramref name="size"/>, its height along <paramref name="up"/>.</summary>
    public static void Box2D(List<(Vector2, Vector2)> lines, Vector2 center, Vector2 up, Vector2 size)
    {
        var right = new Vector2(-up.Y, up.X) * (size.X / 2);
        var u = up * (size.Y / 2);
        Vector2 a = center - right - u, b = center + right - u, c = center + right + u, d = center - right + u;
        lines.Add((a, b));
        lines.Add((b, c));
        lines.Add((c, d));
        lines.Add((d, a));
    }

    // ---------------------------------------------------------------- drawing

    internal void Draw3D(Draw draw, Vector3 position, in ControllerView3D c, bool hasState, in ControllerStateView3D state, in ControllerColors colors)
    {
        var up = UpOf(c);
        var center = Center(position, c);
        _lines3.Clear();
        if (c.Shape == 0) Capsule(_lines3, center, up, c.Radius, HeightOf(c));
        else draw.BoxWire(center, c.Size, colors.Shape, FromUp(up));
        foreach (var (a, b) in _lines3) draw.Line3D(a, b, colors.Shape);

        var feet = Feet(position, c);
        var r = BandRadius(c) * 1.1f;
        _lines3.Clear();
        if (c.StepHeight > 0)
        {
            Ring(_lines3, feet + up * c.StepHeight, up, r);
            foreach (var (a, b) in _lines3) draw.Line3D(a, b, colors.Step);
        }
        _lines3.Clear();
        if (c.SnapToGround > 0)
        {
            Ring(_lines3, feet - up * c.SnapToGround, up, r);
            foreach (var (a, b) in _lines3) draw.Line3D(a, b, colors.Snap);
            draw.Line3D(feet, feet - up * c.SnapToGround, colors.Snap);
        }
        if (hasState && state.IsGrounded)
        {
            draw.Sphere(state.GroundPoint, 0.04f, colors.Ground);
            draw.Line3D(state.GroundPoint, state.GroundPoint + state.GroundNormal * 0.6f, colors.Ground);
        }
    }

    internal void Draw2D(Draw draw, Vector2 position, in ControllerView2D c, bool hasState, in ControllerStateView2D state, in ControllerColors colors)
    {
        var up = UpOf(c);
        var center = position + c.Offset;
        _lines2.Clear();
        if (c.Shape == 0) Capsule2D(_lines2, center, up, c.Size);
        else Box2D(_lines2, center, up, c.Size);
        foreach (var (a, b) in _lines2) draw.Line(a, b, colors.Shape);
        var feet = Feet(position, c);
        var right = new Vector2(-up.Y, up.X) * (c.Size.X / 2 + 4);
        if (c.StepHeight > 0)
        {
            var at = feet + up * c.StepHeight;
            draw.Line(at - right, at + right, colors.Step);
        }
        if (c.SnapToGround > 0)
        {
            var at = feet - up * c.SnapToGround;
            draw.Line(at - right, at + right, colors.Snap);
            draw.Line(feet, at, colors.Snap);
        }
        if (hasState && state.IsGrounded)
        {
            draw.Circle(state.GroundPoint, 2.5f, colors.Ground);
            draw.Line(state.GroundPoint, state.GroundPoint + state.GroundNormal * 20f, colors.Ground);
        }
    }

    // ---------------------------------------------------------------- bridges

    /// <summary>Draws the controllers of one physics package, whose types the editor knows only by reflection.</summary>
    private interface IBridge
    {
        int Record(ControllerDebugDraw owner, Draw draw, IReadOnlyList<Entity> selection, bool all, double now, in ControllerColors colors);
    }

    /// <summary>A short history of hits sampled from the world's last move, aged out after <see cref="HitLifetime"/>.</summary>
    private sealed class HitHistory<T> where T : struct
    {
        public readonly T[] Items = new T[32];
        public readonly double[] Times = new double[32];
        public int Next;

        public void Add(in T hit, double now)
        {
            Items[Next] = hit;
            Times[Next] = now;
            Next = (Next + 1) % Items.Length;
        }
    }

    /// <summary>The bridge to Yeti.Physics3D's controllers.</summary>
    private sealed class Bridge3D<TCtrl, TState, THit> : IBridge
        where TCtrl : struct, IComponent where TState : struct, IComponent where THit : struct
    {
        private readonly Func<TCtrl, ControllerView3D> _ctrl = OptionalTypes.Copier<TCtrl, ControllerView3D>();
        private readonly Func<TState, ControllerStateView3D> _state = OptionalTypes.Copier<TState, ControllerStateView3D>();
        private readonly Func<THit, ControllerHitView3D> _hit = OptionalTypes.Copier<THit, ControllerHitView3D>();
        private readonly SpanGetter<THit> _hits;
        private readonly Query<TCtrl> _query;
        private readonly HitHistory<ControllerHitView3D> _history = new();
        private ControllerHitView3D _last;

        public Bridge3D(World world, object physics)
        {
            _query = world.Query<TCtrl>();
            var getter = physics.GetType().GetProperty("ControllerHits")!.GetMethod!;
            _hits = (SpanGetter<THit>)Delegate.CreateDelegate(typeof(SpanGetter<THit>), physics, getter);
        }

        public int Record(ControllerDebugDraw owner, Draw draw, IReadOnlyList<Entity> selection, bool all, double now, in ControllerColors colors)
        {
            foreach (ref readonly var h in _hits())
            {
                var v = _hit(h);
                if (v.Point == _last.Point && v.Normal == _last.Normal && v.Self == _last.Self) continue; // same move as last frame
                _last = v;
                _history.Add(v, now);
            }
            var n = 0;
            if (all)
                foreach (var chunk in _query.Chunks)
                {
                    var span = chunk.Span1;
                    for (var i = 0; i < span.Length; i++) n += One(owner, draw, chunk.Entities[i], span[i], colors);
                }
            else
                for (var i = 0; i < selection.Count; i++)
                    if (selection[i].IsAlive && selection[i].TryGet<TCtrl>(out var c)) n += One(owner, draw, selection[i], c, colors);
            for (var i = 0; i < _history.Items.Length; i++)
            {
                if (now - _history.Times[i] > HitLifetime || _history.Times[i] == 0) continue;
                ref readonly var h = ref _history.Items[i];
                if (!all && !Contains(selection, h.Self)) continue;
                draw.Line3D(h.Point, h.Point + h.Normal * 0.4f, colors.Hit);
                draw.Sphere(h.Point, 0.03f, colors.Hit);
            }
            return n;
        }

        private int One(ControllerDebugDraw owner, Draw draw, Entity e, in TCtrl c, in ControllerColors colors)
        {
            if (!e.TryGet<Transform3D>(out var t)) return 0;
            var hasState = e.TryGet<TState>(out var s);
            owner.Draw3D(draw, t.Position, _ctrl(c), hasState, hasState ? _state(s) : default, colors);
            return 1;
        }
    }

    /// <summary>The bridge to Yeti.Physics2D's controllers.</summary>
    private sealed class Bridge2D<TCtrl, TState, THit> : IBridge
        where TCtrl : struct, IComponent where TState : struct, IComponent where THit : struct
    {
        private readonly Func<TCtrl, ControllerView2D> _ctrl = OptionalTypes.Copier<TCtrl, ControllerView2D>();
        private readonly Func<TState, ControllerStateView2D> _state = OptionalTypes.Copier<TState, ControllerStateView2D>();
        private readonly Func<THit, ControllerHitView2D> _hit = OptionalTypes.Copier<THit, ControllerHitView2D>();
        private readonly SpanGetter<THit> _hits;
        private readonly Query<TCtrl> _query;
        private readonly HitHistory<ControllerHitView2D> _history = new();
        private ControllerHitView2D _last;

        public Bridge2D(World world, object physics)
        {
            _query = world.Query<TCtrl>();
            var getter = physics.GetType().GetProperty("ControllerHits")!.GetMethod!;
            _hits = (SpanGetter<THit>)Delegate.CreateDelegate(typeof(SpanGetter<THit>), physics, getter);
        }

        public int Record(ControllerDebugDraw owner, Draw draw, IReadOnlyList<Entity> selection, bool all, double now, in ControllerColors colors)
        {
            foreach (ref readonly var h in _hits())
            {
                var v = _hit(h);
                if (v.Point == _last.Point && v.Normal == _last.Normal && v.Self == _last.Self) continue;
                _last = v;
                _history.Add(v, now);
            }
            var n = 0;
            if (all)
                foreach (var chunk in _query.Chunks)
                {
                    var span = chunk.Span1;
                    for (var i = 0; i < span.Length; i++) n += One(owner, draw, chunk.Entities[i], span[i], colors);
                }
            else
                for (var i = 0; i < selection.Count; i++)
                    if (selection[i].IsAlive && selection[i].TryGet<TCtrl>(out var c)) n += One(owner, draw, selection[i], c, colors);
            for (var i = 0; i < _history.Items.Length; i++)
            {
                if (now - _history.Times[i] > HitLifetime || _history.Times[i] == 0) continue;
                ref readonly var h = ref _history.Items[i];
                if (!all && !Contains(selection, h.Self)) continue;
                draw.Line(h.Point, h.Point + h.Normal * 16f, colors.Hit);
            }
            return n;
        }

        private int One(ControllerDebugDraw owner, Draw draw, Entity e, in TCtrl c, in ControllerColors colors)
        {
            if (!e.TryGet<Transform2D>(out var t)) return 0;
            var hasState = e.TryGet<TState>(out var s);
            owner.Draw2D(draw, t.Position, _ctrl(c), hasState, hasState ? _state(s) : default, colors);
            return 1;
        }
    }

    private static bool Contains(IReadOnlyList<Entity> list, Entity e)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i] == e) return true;
        return false;
    }
}
