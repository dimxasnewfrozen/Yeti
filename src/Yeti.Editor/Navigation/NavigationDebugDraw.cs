using System.Numerics;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// View &gt; Navigation: the navmesh's triangles (coloured by area) and boundary edges, off-mesh links as arcs, agents
/// with their steering and paths, and the 2D grid's blocked and costly cells. The navmesh is copied into editor views
/// only when its version changes; per frame it only records lines.
/// </summary>
internal sealed class NavigationDebugDraw(NavBridge nav)
{
    /// <summary>Lift above the navmesh so its lines aren't hidden in the floor, in meters.</summary>
    public const float Lift = 0.04f;

    /// <summary>The most grid cells drawn (bigger grids draw their outline only).</summary>
    public const int MaxGridCells = 65536;

    private NavTriangleView[] _triangles = [];
    private NavEdgeView[] _edges = [];
    private NavLinkView[] _links = [];
    private int _triangleCount, _edgeCount, _linkCount;
    private int _version = -1;
    private readonly List<(Vector2 Min, Vector2 Size, byte Cost)> _cells = [];
    private int _gridVersion = -1;
    private readonly Vector3[] _corners = new Vector3[64];

    /// <summary>How many triangles the last refresh copied.</summary>
    public int TriangleCount => _triangleCount;

    /// <summary>Records the navigation view into <paramref name="draw"/> (call in <see cref="Phase.Update"/>).</summary>
    public void Record(Draw draw)
    {
        Refresh();
        for (var i = 0; i < _triangleCount; i++)
        {
            ref readonly var t = ref _triangles[i];
            var c = AreaColor(t.Area);
            var up = new Vector3(0, Lift, 0);
            draw.Line3D(t.A + up, t.B + up, c);
            draw.Line3D(t.B + up, t.C + up, c);
            draw.Line3D(t.C + up, t.A + up, c);
        }
        var boundary = new Color(240, 240, 255, 255);
        for (var i = 0; i < _edgeCount; i++)
        {
            ref readonly var e = ref _edges[i];
            if (e.IsBoundary) draw.Line3D(e.A + new Vector3(0, Lift * 1.5f, 0), e.B + new Vector3(0, Lift * 1.5f, 0), boundary);
        }
        var linkColor = new Color(255, 170, 60, 255);
        for (var i = 0; i < _linkCount; i++) Arc(draw, _links[i], linkColor);
        Agents(draw);
        Grid(draw);
    }

    private void Refresh()
    {
        var version = nav.MeshVersion;
        if (version == _version) return;
        _version = version;
        _triangleCount = Copy(nav.Triangles, ref _triangles);
        _edgeCount = Copy(nav.Edges, ref _edges);
        _linkCount = Copy(nav.Links, ref _links);
    }

    private static int Copy<T>(NavListReader<T> reader, ref T[] into) where T : struct
    {
        var n = reader.Fill();
        if (into.Length < n) into = new T[Math.Max(n, into.Length * 2)];
        for (var i = 0; i < n; i++) into[i] = reader[i];
        return n;
    }

    /// <summary>An off-mesh link as an arc from start to end (a parabola rising a quarter of its length), with end markers.</summary>
    internal static void Arc(Draw draw, in NavLinkView link, Color color)
    {
        const int segments = 12;
        var rise = Vector3.Distance(link.Start, link.End) * 0.25f + 0.2f;
        var previous = link.Start;
        for (var k = 1; k <= segments; k++)
        {
            var next = ArcPoint(link.Start, link.End, rise, k / (float)segments);
            draw.Line3D(previous, next, color);
            previous = next;
        }
        draw.SphereWire(link.Start, MathF.Max(link.Radius, 0.1f), color);
        if (link.Bidirectional) draw.SphereWire(link.End, MathF.Max(link.Radius, 0.1f), color);
        else draw.Sphere(link.End, 0.06f, color);
    }

    /// <summary>The point at <paramref name="t"/> (0..1) on a link arc: linear from start to end plus a parabola of height <paramref name="rise"/>.</summary>
    internal static Vector3 ArcPoint(Vector3 start, Vector3 end, float rise, float t) =>
        Vector3.Lerp(start, end, t) + new Vector3(0, 4 * rise * t * (1 - t), 0);

    private void Agents(Draw draw)
    {
        var n = nav.Agents.Fill();
        var body = new Color(120, 230, 120, 255);
        var path = new Color(250, 240, 120, 255);
        var steer = new Color(255, 120, 200, 255);
        for (var i = 0; i < n; i++)
        {
            var a = nav.Agents[i];
            var corners = nav.GetPath(a.Entity, _corners);
            if (a.Is3D)
            {
                draw.SphereWire(a.Position + new Vector3(0, a.Radius, 0), MathF.Max(a.Radius, 0.05f), body);
                draw.Line3D(a.Position + new Vector3(0, 0.1f, 0), a.SteeringTarget + new Vector3(0, 0.1f, 0), steer);
                draw.Line3D(a.Position + new Vector3(0, 0.15f, 0), a.Position + new Vector3(0, 0.15f, 0) + a.DesiredVelocity * 0.5f, body);
                var previous = a.Position;
                for (var k = 0; k < corners; k++)
                {
                    draw.Line3D(previous + new Vector3(0, 0.08f, 0), _corners[k] + new Vector3(0, 0.08f, 0), path);
                    draw.Sphere(_corners[k] + new Vector3(0, 0.08f, 0), 0.05f, path);
                    previous = _corners[k];
                }
            }
            else
            {
                var p = new Vector2(a.Position.X, a.Position.Y);
                draw.CircleOutline(p, MathF.Max(a.Radius, 2f), body);
                draw.Line(p, new Vector2(a.SteeringTarget.X, a.SteeringTarget.Y), steer);
                var previous = p;
                for (var k = 0; k < corners; k++)
                {
                    var c = new Vector2(_corners[k].X, _corners[k].Y);
                    draw.Line(previous, c, path, 2f);
                    draw.Circle(c, 2.5f, path);
                    previous = c;
                }
            }
        }
    }

    private void Grid(Draw draw)
    {
        int w = nav.GridWidth, h = nav.GridHeight;
        if (w <= 0 || h <= 0) return;
        var cell = nav.GridCellSize;
        var origin = nav.GridOrigin;
        draw.RectOutline(origin, new Vector2(w * cell.X, h * cell.Y), new Color(120, 200, 255, 255));
        if ((long)w * h > MaxGridCells) return;
        var version = nav.GridVersion;
        if (version != _gridVersion)
        {
            _gridVersion = version;
            _cells.Clear();
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var cost = nav.GridCost(x, y);
                    if (cost != 1) _cells.Add((origin + new Vector2(x * cell.X, y * cell.Y), cell, cost));
                }
        }
        foreach (var (min, size, cost) in _cells)
            draw.Rect(min, size, cost == 0 ? new Color(230, 60, 60, 90) : new Color(240, 200, 60, (byte)Math.Min(40 + cost, 160)));
    }

    /// <summary>A colour per navmesh area: the default walkable area is blue, others get distinct hues.</summary>
    internal static Color AreaColor(byte area)
    {
        if (area == 63) return new Color(60, 170, 230, 200);
        var hue = area * 0.618034f % 1f;
        return Hsv(hue, 0.65f, 0.95f, 200);
    }

    private static Color Hsv(float h, float s, float v, byte a)
    {
        var i = (int)(h * 6) % 6;
        var f = h * 6 - MathF.Floor(h * 6);
        float p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
        var (r, g, b) = i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
        return new Color((byte)(r * 255), (byte)(g * 255), (byte)(b * 255), a);
    }
}
