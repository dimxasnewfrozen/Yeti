using System.Numerics;
using ImGuiNET;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// The edit view's grid and snapping (D-029): the toolbar toggles and steps (seeded from <see cref="EditorConfig"/>),
/// absolute snap helpers, the 2D grid (screen-space lines at the snap step that fade with zoom) and the 3D ground grid on
/// y = 0 (minor and major lines, depth-tested through <see cref="Draw"/>).
/// </summary>
/// <remarks>
/// Snapping is absolute: a position lands on a multiple of the step, a rotation on a multiple of the angle step, a
/// scale on a multiple of the scale step. Holding Ctrl while dragging a gizmo or placing a prefab inverts the toggle.
/// </remarks>
internal sealed class GridSettings(EditorConfig config)
{
    private readonly EditorColors _colors = config.Colors;
    public bool Show = config.ShowGrid;
    public bool Snap = config.Snap;
    public float Step2D = config.SnapMove2D;
    public float Step3D = config.SnapMove3D;
    public float AngleDegrees = config.SnapAngleDegrees;
    public float ScaleStep = config.SnapScale;

    /// <summary>Gizmo pivot: the selection's centre (true) or the active entity's origin.</summary>
    public bool PivotCenter = config.PivotAtCenter;

    // Set by the editor UI each frame for the 3D grid system, which records in Update (before the render).
    internal bool Visible3D;
    internal CameraView View3D;
    internal Vector3 Target3D;   // the orbit camera's target
    internal float Distance3D;   // and its distance from the camera

    /// <summary>Major 2D lines every this many steps.</summary>
    private readonly int _major2D = Math.Max(1, config.GridMajorEvery2D);

    public float MoveStep(bool is3D) => is3D ? Step3D : Step2D;

    /// <summary>Whether to snap now: the toggle, inverted while Ctrl is held.</summary>
    public bool SnapNow(bool ctrl) => Snap != ctrl;

    public static float SnapTo(float value, float step) => step > 0 ? MathF.Round(value / step) * step : value;

    public Vector2 SnapPoint(Vector2 p) => new(SnapTo(p.X, Step2D), SnapTo(p.Y, Step2D));
    public Vector3 SnapPoint(Vector3 p) => new(SnapTo(p.X, Step3D), SnapTo(p.Y, Step3D), SnapTo(p.Z, Step3D));

    // ---------------------------------------------------------------- 2D

    /// <summary>Draws the 2D grid on ImGui's background list (under the gizmos). The editor camera has no rotation.</summary>
    public void Draw2D(in CameraView view)
    {
        if (!Show || Step2D <= 0) return;
        var dl = ImGui.GetBackgroundDrawList();
        var x0 = view.ViewportX;
        var y0 = view.ViewportY;
        var x1 = x0 + view.ViewportWidth;
        var y1 = y0 + view.ViewportHeight;
        var a = view.ScreenToWorld(new Vector2(x0, y0));
        var b = view.ScreenToWorld(new Vector2(x1, y1));
        var min = Vector2.Min(a, b);
        var max = Vector2.Max(a, b);
        var pixels = Step2D * view.Zoom / UiScaling.Current; // spacing in UI-scaled pixels, so the fade matches on high DPI
        // Minor lines fade out as they crowd together; major lines take over, then fade too.
        Lines(dl, in view, min, max, Step2D, Fade(pixels), 0.16f, _colors.GridLine);
        Lines(dl, in view, min, max, Step2D * _major2D, Fade(pixels * _major2D), 0.32f, _colors.GridLine);
        // The world axes.
        var o = view.WorldToScreen(Vector2.Zero);
        if (o.X >= x0 && o.X <= x1) dl.AddLine(new Vector2(o.X, y0), new Vector2(o.X, y1), EditorGui.ToU32(_colors.AxisY.WithAlpha(0.55f)), UiScaling.Px(1.5f));
        if (o.Y >= y0 && o.Y <= y1) dl.AddLine(new Vector2(x0, o.Y), new Vector2(x1, o.Y), EditorGui.ToU32(_colors.AxisX.WithAlpha(0.55f)), UiScaling.Px(1.5f));
    }

    private static void Lines(ImDrawListPtr dl, in CameraView view, Vector2 min, Vector2 max, float step, float fade, float alpha, Color line)
    {
        if (fade <= 0) return;
        float x0 = view.ViewportX, y0 = view.ViewportY, x1 = x0 + view.ViewportWidth, y1 = y0 + view.ViewportHeight;
        var col = EditorGui.ToU32(line.WithAlpha(line.A / 255f * alpha * fade));
        var thickness = UiScaling.Px(1f);
        // Integer line indices, not float accumulation: no drift, and the count is exact.
        long ix0 = (long)MathF.Ceiling(min.X / step), ix1 = (long)MathF.Floor(max.X / step);
        for (var i = ix0; i <= ix1; i++)
        {
            var sx = view.WorldToScreen(new Vector2(i * step, 0)).X;
            dl.AddLine(new Vector2(sx, y0), new Vector2(sx, y1), col, thickness);
        }
        long iy0 = (long)MathF.Ceiling(min.Y / step), iy1 = (long)MathF.Floor(max.Y / step);
        for (var i = iy0; i <= iy1; i++)
        {
            var sy = view.WorldToScreen(new Vector2(0, i * step)).Y;
            dl.AddLine(new Vector2(x0, sy), new Vector2(x1, sy), col, thickness);
        }
    }

    /// <summary>0 below 5 pixels between lines, 1 from 20 up.</summary>
    private static float Fade(float pixels) => Math.Clamp((pixels - 5f) / 15f, 0f, 1f);

    // ---------------------------------------------------------------- 3D

    /// <summary>The 3D grid's radius around the camera's target, in multiples of the camera's distance to it.</summary>
    private readonly float _gridRadiusFactor = config.GridRadius3D;

    /// <summary>
    /// Records the ground grid on y = 0 around where the camera looks: minor lines at the snap step times a power of 4
    /// (so they stay at least ~12 pixels apart), major lines every 4 minor ones, and the X (red) and Z (blue) axes.
    /// The grid is a disc around the editor camera's target (on y = 0), of radius <see cref="EditorConfig.GridRadius3D"/> times the
    /// camera's distance to the target, so at low angles it ends near the scene instead of running out to the horizon.
    /// Called in <see cref="Phase.Update"/> with the previous frame's editor view.
    /// </summary>
    public void Record3D(Draw draw)
    {
        if (!Visible3D || !Show || Step3D <= 0) return;
        var view = View3D;
        var focus = view.Forward.Y < -1e-3f
            ? view.Position + view.Forward * (-view.Position.Y / view.Forward.Y)
            : new Vector3(view.Position.X, 0, view.Position.Z);
        var distance = MathF.Max(0.5f, Vector3.Distance(view.Position, focus));
        if (distance > 500f) // looking at the horizon: keep the grid near the camera
        {
            focus = new Vector3(view.Position.X, 0, view.Position.Z);
            distance = MathF.Max(0.5f, MathF.Abs(view.Position.Y));
        }
        var perPixel = 2f * distance / (MathF.Max(1e-6f, view.Projection.M22) * Math.Max(1, view.ViewportHeight));
        var minor = Step3D;
        perPixel *= UiScaling.Current; // line spacing in UI-scaled pixels
        while (minor / perPixel < 12f && minor < 1e5f) minor *= 4;
        var major = minor * 4;
        const int half = 40; // minor lines each way
        // The disc's centre and radius: the orbit target and distance (the view's focus as a fallback).
        var center = Distance3D > 0 ? new Vector3(Target3D.X, 0, Target3D.Z) : focus;
        var radius = MathF.Min(minor * half, MathF.Max(1f, Distance3D > 0 ? Distance3D : distance) * _gridRadiusFactor);
        var cx = MathF.Round(center.X / major) * major;
        var cz = MathF.Round(center.Z / major) * major;
        var line = _colors.GridLine;
        var minorCol = line.WithAlpha((byte)(line.A * 40 / 255 * Math.Clamp((minor / perPixel - 12f) / 12f + 0.5f, 0f, 1f)));
        var majorCol = line.WithAlpha((byte)(line.A * 90 / 255));
        var axisXCol = _colors.AxisX.WithAlpha((byte)200);
        var axisZCol = _colors.AxisZ.WithAlpha((byte)200);
        for (var i = -half; i <= half; i++)
        {
            var x = cx + i * minor;
            var z = cz + i * minor;
            var isMajorX = MathF.Abs(SnapTo(x, major) - x) < minor * 0.01f;
            var isMajorZ = MathF.Abs(SnapTo(z, major) - z) < minor * 0.01f;
            var axisX = MathF.Abs(x) < minor * 0.01f;
            var axisZ = MathF.Abs(z) < minor * 0.01f;
            // Chords of the disc around the focus.
            var dx = x - center.X;
            if (MathF.Abs(dx) < radius)
            {
                var c = MathF.Sqrt(radius * radius - dx * dx);
                draw.Line3D(new Vector3(x, 0, center.Z - c), new Vector3(x, 0, center.Z + c),
                    axisX ? axisZCol : isMajorX ? majorCol : minorCol);
            }
            var dz = z - center.Z;
            if (MathF.Abs(dz) < radius)
            {
                var c = MathF.Sqrt(radius * radius - dz * dz);
                draw.Line3D(new Vector3(center.X - c, 0, z), new Vector3(center.X + c, 0, z),
                    axisZ ? axisXCol : isMajorZ ? majorCol : minorCol);
            }
        }
    }
}
