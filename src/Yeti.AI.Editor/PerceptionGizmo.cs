using System.Numerics;
using Yeti.Editor;

namespace Yeti.AI.Editor;

/// <summary>
/// Draws each <see cref="Perception"/> agent's sight cone and hearing radius in the edit view, plus lines to the targets
/// it knows (solid while in sight, faint when remembered) and their last known positions. By default only the selected
/// entities' (<see cref="SelectedOnly"/>).
/// </summary>
internal sealed class PerceptionGizmo(App app) : IEditorGizmo
{
    private static readonly Color Sight = new(255, 220, 90, 200);
    private static readonly Color Hearing = new(120, 180, 255, 150);
    private static readonly Color Seen = new(255, 90, 70, 255);
    private static readonly Color Remembered = new(255, 150, 120, 120);
    private const int Segments = 24;

    private readonly Query<Perception> _query = app.World.Query<Perception>();
    private readonly AIPerception? _perception = app.Resources.TryGet<AIPerception>(out var p) ? p : null;

    /// <summary>Whether only selected entities are drawn. True by default.</summary>
    public bool SelectedOnly { get; set; } = true;

    /// <summary>Whether the gizmo draws at all (the View menu toggles it).</summary>
    public bool Show { get; set; } = true;

    public void Draw(EditorContext context)
    {
        if (!Show) return;
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var e = chunk.Entities[i];
                if (SelectedOnly && !context.State.IsSelected(e)) continue;
                DrawAgent(context, e, chunk.Span1[i]);
            }
    }

    private void DrawAgent(EditorContext context, Entity e, in Perception p)
    {
        AIPerception.GetEye(e, p, out var eye, out var forward);
        if (forward == Vector3.Zero) forward = Vector3.UnitZ;
        var up = MathF.Abs(Vector3.Dot(forward, Vector3.UnitY)) > 0.95f ? Vector3.UnitZ : Vector3.UnitY;
        if (!context.Viewport.Is3D) up = Vector3.UnitZ; // 2D: the cone lies in the XY plane

        foreach (var (a, b) in Cone.Lines(eye, forward, up, p.SightRange, p.SightAngle, Segments)) Line(context, a, b, Sight);
        if (p.HearingRadius > 0)
        {
            // The hearing ring lies in the plane across up (the ground in 3D, the screen in 2D).
            var u1 = Vector3.Cross(up, forward);
            u1 = u1.LengthSquared() > 1e-8f ? Vector3.Normalize(u1) : Vector3.UnitX;
            var u2 = Vector3.Cross(up, u1);
            for (var s = 0; s < Segments * 2; s++)
            {
                var t0 = s * MathF.Tau / (Segments * 2);
                var t1 = (s + 1) * MathF.Tau / (Segments * 2);
                Line(context, eye + (u1 * MathF.Cos(t0) + u2 * MathF.Sin(t0)) * p.HearingRadius,
                    eye + (u1 * MathF.Cos(t1) + u2 * MathF.Sin(t1)) * p.HearingRadius, Hearing);
            }
        }
        if (_perception == null) return;
        foreach (var t in _perception.GetKnownTargets(e))
        {
            var color = t.Visible ? Seen : Remembered;
            Line(context, eye, t.LastPosition, color);
            if (context.Viewport.TryWorldToScreen(t.LastPosition, out var at)) context.Gui.DrawCircle(at, 6f, color, 2f);
        }
    }

    private static void Line(EditorContext context, Vector3 a, Vector3 b, Color color)
    {
        if (context.Viewport.TryWorldToScreen(a, out var sa) && context.Viewport.TryWorldToScreen(b, out var sb)) context.Gui.DrawLine(sa, sb, color, 1.5f);
    }
}

/// <summary>The lines of a sight cone, as plain math (tests check it without a UI).</summary>
internal static class Cone
{
    /// <summary>
    /// The cone's outline: the rays at its edge in the horizontal (around <paramref name="up"/>) and vertical planes, and
    /// the arcs joining their ends. A full circle (360°) gives just the arcs.
    /// </summary>
    public static List<(Vector3 A, Vector3 B)> Lines(Vector3 eye, Vector3 forward, Vector3 up, float range, float angleDegrees, int segments)
    {
        var lines = new List<(Vector3, Vector3)>();
        if (!(range > 0)) return lines;
        var half = Math.Clamp(angleDegrees, 0f, 360f) * 0.5f * MathF.PI / 180f;
        var side = Vector3.Cross(up, forward);
        side = side.LengthSquared() > 1e-8f ? Vector3.Normalize(side) : Vector3.UnitX;
        var vertical = Vector3.Normalize(Vector3.Cross(forward, side));
        foreach (var axis in (ReadOnlySpan<Vector3>)[up, side])
        {
            var plane = axis == up ? side : vertical; // the arc's plane: forward and this direction
            Vector3 Dir(float a) => forward * MathF.Cos(a) + plane * MathF.Sin(a);
            if (half < MathF.PI)
            {
                lines.Add((eye, eye + Dir(-half) * range));
                lines.Add((eye, eye + Dir(half) * range));
            }
            for (var s = 0; s < segments; s++)
            {
                var a0 = -half + 2 * half * s / segments;
                var a1 = -half + 2 * half * (s + 1) / segments;
                lines.Add((eye + Dir(a0) * range, eye + Dir(a1) * range));
            }
        }
        return lines;
    }
}
