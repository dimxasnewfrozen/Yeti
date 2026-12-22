using System.Numerics;

namespace Yeti.Navigation;

/// <summary>
/// The input of a navmesh bake: world-space triangles (the level), off-mesh links (jumps, ladders) and area volumes
/// (water, roads, holes). Fill it yourself, or let <see cref="INavGeometrySource"/>s fill it from the world
/// (<see cref="NavMesh3D.BakeAsync()"/>). Units are meters, +Y up.
/// </summary>
/// <remarks>
/// <para>
/// <b>Triangles</b> are walkable where they face up within <see cref="NavMeshSettings.AgentMaxSlope"/>; every triangle,
/// whatever it faces, blocks the space it occupies. Winding is counter-clockwise seen from the front (the glTF and OBJ
/// convention, and that of Yeti.Physics3D's mesh colliders): a floor's front faces +Y.
/// </para>
/// <para>
/// Not thread-safe. A bake copies what it needs before it leaves the calling thread, so the geometry can be reused or
/// cleared right after a bake starts.
/// </para>
/// </remarks>
public sealed class NavGeometry
{
    internal float[] Vertices = new float[3 * 64];
    internal int[] Indices = new int[3 * 64];
    internal int VertexFloats;
    internal int IndexCount;
    internal readonly List<NavOffMeshLink> Links = [];
    internal readonly List<AreaVolume> Volumes = [];

    /// <summary>A convex prism whose ground gets an area type.</summary>
    internal struct AreaVolume
    {
        public float[] Verts; // x, y, z per corner (y unused)
        public float MinY;
        public float MaxY;
        public byte Area;
    }

    /// <summary>The number of vertices added.</summary>
    public int VertexCount => VertexFloats / 3;

    /// <summary>The number of triangles added.</summary>
    public int TriangleCount => IndexCount / 3;

    /// <summary>The number of off-mesh links added.</summary>
    public int OffMeshLinkCount => Links.Count;

    /// <summary>The number of area volumes added.</summary>
    public int AreaVolumeCount => Volumes.Count;

    /// <summary>Removes everything, keeping the buffers.</summary>
    public void Clear()
    {
        VertexFloats = 0;
        IndexCount = 0;
        Links.Clear();
        Volumes.Clear();
    }

    /// <summary>Adds triangles in world space.</summary>
    /// <param name="vertices">Positions.</param>
    /// <param name="indices">Three indices per triangle into <paramref name="vertices"/>.</param>
    /// <exception cref="ArgumentException">The index count isn't a multiple of 3, an index is out of range, or a vertex isn't finite.</exception>
    public void AddTriangles(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices) =>
        AddTriangles(vertices, indices, Matrix4x4.Identity);

    /// <summary>Adds triangles, transformed by <paramref name="transform"/> (model to world).</summary>
    /// <param name="vertices">Positions in model space.</param>
    /// <param name="indices">Three indices per triangle into <paramref name="vertices"/>.</param>
    /// <param name="transform">Model to world. A mirroring transform flips the winding back, so floors stay floors.</param>
    /// <exception cref="ArgumentException">The index count isn't a multiple of 3, an index is out of range, or a vertex isn't finite.</exception>
    public void AddTriangles(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, in Matrix4x4 transform)
    {
        if (indices.Length % 3 != 0) throw new ArgumentException("Triangle indices come in threes.", nameof(indices));
        foreach (var i in indices)
            if ((uint)i >= (uint)vertices.Length)
                throw new ArgumentException($"Index {i} is out of range (there are {vertices.Length} vertices).", nameof(indices));
        var flip = transform.GetDeterminant() < 0;
        var baseVertex = VertexCount;
        EnsureVertices(vertices.Length);
        foreach (var v in vertices)
        {
            var w = Vector3.Transform(v, transform);
            if (!float.IsFinite(w.X) || !float.IsFinite(w.Y) || !float.IsFinite(w.Z))
            {
                VertexFloats = baseVertex * 3;
                throw new ArgumentException($"Vertex {v} isn't finite after the transform.", nameof(vertices));
            }
            Vertices[VertexFloats++] = w.X;
            Vertices[VertexFloats++] = w.Y;
            Vertices[VertexFloats++] = w.Z;
        }
        EnsureIndices(indices.Length);
        for (var t = 0; t < indices.Length; t += 3)
        {
            Indices[IndexCount++] = baseVertex + indices[t];
            Indices[IndexCount++] = baseVertex + indices[flip ? t + 2 : t + 1];
            Indices[IndexCount++] = baseVertex + indices[flip ? t + 1 : t + 2];
        }
    }

    /// <summary>Adds a box of full size <paramref name="size"/>, centered at the origin of <paramref name="transform"/>.</summary>
    public void AddBox(Vector3 size, in Matrix4x4 transform)
    {
        var h = size * 0.5f;
        Span<Vector3> v =
        [
            new(-h.X, -h.Y, -h.Z), new(h.X, -h.Y, -h.Z), new(h.X, h.Y, -h.Z), new(-h.X, h.Y, -h.Z),
            new(-h.X, -h.Y, h.Z), new(h.X, -h.Y, h.Z), new(h.X, h.Y, h.Z), new(-h.X, h.Y, h.Z),
        ];
        ReadOnlySpan<int> i =
        [
            0, 2, 1, 0, 3, 2, // -Z
            4, 5, 6, 4, 6, 7, // +Z
            0, 4, 7, 0, 7, 3, // -X
            1, 2, 6, 1, 6, 5, // +X
            3, 7, 6, 3, 6, 2, // +Y (top)
            0, 1, 5, 0, 5, 4, // -Y
        ];
        AddTriangles(v, i, transform);
    }

    /// <summary>Adds a sphere of <paramref name="radius"/>, centered at the origin of <paramref name="transform"/>.</summary>
    /// <param name="radius">The radius in meters.</param>
    /// <param name="transform">Model to world.</param>
    /// <param name="segments">Segments around (at least 3); rings are half as many. Defaults to 12.</param>
    public void AddSphere(float radius, in Matrix4x4 transform, int segments = 12) =>
        AddCapsule(radius, 2 * radius, transform, segments);

    /// <summary>
    /// Adds a capsule along the local Y axis, <paramref name="height"/> tall in total (caps included), centered at the
    /// origin of <paramref name="transform"/>. A height below twice the radius gives a sphere.
    /// </summary>
    /// <param name="radius">The radius in meters.</param>
    /// <param name="height">The total height in meters.</param>
    /// <param name="transform">Model to world.</param>
    /// <param name="segments">Segments around (at least 3); rings per cap are a quarter as many (at least 2). Defaults to 12.</param>
    public void AddCapsule(float radius, float height, in Matrix4x4 transform, int segments = 12)
    {
        segments = Math.Max(3, segments);
        var capRings = Math.Max(2, segments / 4);
        var half = MathF.Max(0, height * 0.5f - radius);
        // Rings from bottom pole to top pole: capRings-1 in the bottom cap, capRings-1 in the top, plus the poles.
        var ringCount = 2 * capRings; // latitude rings excluding poles, with the two equator rings (one per cap)
        var vertCount = 2 + ringCount * segments;
        var v = vertCount <= 512 ? stackalloc Vector3[vertCount] : new Vector3[vertCount];
        v[0] = new Vector3(0, -half - radius, 0);
        v[vertCount - 1] = new Vector3(0, half + radius, 0);
        var n = 1;
        for (var r = 0; r < ringCount; r++)
        {
            // Bottom cap rings r = 0..capRings-1 go from near the bottom pole up to the equator; top cap mirrored.
            var bottom = r < capRings;
            var k = bottom ? r + 1 : r - capRings; // 1..capRings for bottom, 0..capRings-1 for top
            var phi = bottom ? -MathF.PI / 2 + MathF.PI / 2 * k / capRings : MathF.PI / 2 * k / capRings;
            var y = MathF.Sin(phi) * radius + (bottom ? -half : half);
            var rr = MathF.Cos(phi) * radius;
            for (var s = 0; s < segments; s++)
            {
                var a = MathF.Tau * s / segments;
                v[n++] = new Vector3(MathF.Cos(a) * rr, y, MathF.Sin(a) * rr);
            }
        }
        var triCount = 2 * segments + 2 * segments * (ringCount - 1);
        var idx = triCount * 3 <= 2048 ? stackalloc int[triCount * 3] : new int[triCount * 3];
        var m = 0;
        for (var s = 0; s < segments; s++)
        {
            var s1 = (s + 1) % segments;
            // Bottom fan (faces -Y).
            idx[m++] = 0; idx[m++] = 1 + s; idx[m++] = 1 + s1;
            // Top fan (faces +Y).
            var top = 1 + (ringCount - 1) * segments;
            idx[m++] = vertCount - 1; idx[m++] = top + s1; idx[m++] = top + s;
        }
        for (var r = 0; r < ringCount - 1; r++)
        {
            var a0 = 1 + r * segments;
            var b0 = a0 + segments;
            for (var s = 0; s < segments; s++)
            {
                var s1 = (s + 1) % segments;
                idx[m++] = a0 + s; idx[m++] = b0 + s; idx[m++] = b0 + s1;
                idx[m++] = a0 + s; idx[m++] = b0 + s1; idx[m++] = a0 + s1;
            }
        }
        AddTriangles(v, idx[..m], transform);
    }

    /// <summary>Adds an off-mesh link with world-space endpoints (a jump, drop or ladder between two navmesh points).</summary>
    /// <exception cref="ArgumentException">An endpoint isn't finite, or the radius is negative.</exception>
    public void AddOffMeshLink(in NavOffMeshLink link)
    {
        if (!IsFinite(link.Start) || !IsFinite(link.End)) throw new ArgumentException("Off-mesh link endpoints must be finite.", nameof(link));
        if (!(link.Radius >= 0)) throw new ArgumentException("Off-mesh link radius must be non-negative.", nameof(link));
        Links.Add(link);
    }

    /// <summary>
    /// Marks everything inside an axis-aligned box as <paramref name="area"/> (<see cref="NavArea.NotWalkable"/> carves
    /// a hole). Later volumes win where they overlap.
    /// </summary>
    public void AddAreaBox(Vector3 min, Vector3 max, byte area)
    {
        ReadOnlySpan<Vector3> corners = [new(min.X, 0, min.Z), new(max.X, 0, min.Z), new(max.X, 0, max.Z), new(min.X, 0, max.Z)];
        AddAreaVolume(corners, min.Y, max.Y, area);
    }

    /// <summary>
    /// Marks everything inside a convex prism as <paramref name="area"/>: the polygon <paramref name="corners"/> (X and Z
    /// used, Y ignored), extruded from <paramref name="minY"/> to <paramref name="maxY"/>.
    /// </summary>
    /// <exception cref="ArgumentException">Fewer than 3 corners, a value isn't finite, or the area is 64 or more.</exception>
    public void AddAreaVolume(ReadOnlySpan<Vector3> corners, float minY, float maxY, byte area)
    {
        if (corners.Length < 3) throw new ArgumentException("An area volume needs at least 3 corners.", nameof(corners));
        if (area >= NavArea.Count) throw new ArgumentException("Areas are 0..63.", nameof(area));
        if (!float.IsFinite(minY) || !float.IsFinite(maxY)) throw new ArgumentException("Heights must be finite.", nameof(minY));
        var verts = new float[corners.Length * 3];
        for (var i = 0; i < corners.Length; i++)
        {
            if (!IsFinite(corners[i])) throw new ArgumentException("Corners must be finite.", nameof(corners));
            verts[i * 3] = corners[i].X;
            verts[i * 3 + 1] = minY;
            verts[i * 3 + 2] = corners[i].Z;
        }
        Volumes.Add(new AreaVolume { Verts = verts, MinY = MathF.Min(minY, maxY), MaxY = MathF.Max(minY, maxY), Area = area });
    }

    /// <summary>The bounds of the triangles. False when there are none.</summary>
    public bool TryGetBounds(out Vector3 min, out Vector3 max)
    {
        min = new Vector3(float.MaxValue);
        max = new Vector3(float.MinValue);
        if (VertexFloats == 0) { min = max = default; return false; }
        for (var i = 0; i < VertexFloats; i += 3)
        {
            var p = new Vector3(Vertices[i], Vertices[i + 1], Vertices[i + 2]);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return true;
    }

    /// <summary>A deep copy, so a bake can run on another thread.</summary>
    public NavGeometry Copy()
    {
        var c = new NavGeometry
        {
            Vertices = Vertices.AsSpan(0, VertexFloats).ToArray(),
            Indices = Indices.AsSpan(0, IndexCount).ToArray(),
            VertexFloats = VertexFloats,
            IndexCount = IndexCount,
        };
        c.Links.AddRange(Links);
        foreach (var v in Volumes) c.Volumes.Add(v with { Verts = (float[])v.Verts.Clone() });
        return c;
    }

    internal static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private void EnsureVertices(int more)
    {
        var need = VertexFloats + more * 3;
        if (need > Vertices.Length) Array.Resize(ref Vertices, Math.Max(need, Vertices.Length * 2));
    }

    private void EnsureIndices(int more)
    {
        var need = IndexCount + more;
        if (need > Indices.Length) Array.Resize(ref Indices, Math.Max(need, Indices.Length * 2));
    }
}

/// <summary>
/// Adds world geometry to a bake. <see cref="NavMesh3D.BakeAsync()"/> calls every source in
/// <see cref="NavMesh3D.Sources"/> on the main thread, then bakes on a background thread. Yeti.Navigation.Physics3D
/// provides one that reads static colliders; games add their own (terrain, procedural levels, ...).
/// </summary>
public interface INavGeometrySource
{
    /// <summary>Adds this source's triangles, links and area volumes, in world space. Runs on the main thread.</summary>
    /// <param name="world">The app's world.</param>
    /// <param name="geometry">The bake input to add to.</param>
    void Collect(World world, NavGeometry geometry);
}

/// <summary>
/// An off-mesh link: a connection between two navmesh points that agents can't walk between, such as a jump, a drop
/// or a ladder. As a component, <see cref="Start"/> and <see cref="End"/> are in the entity's local space (its
/// <see cref="Transforms.Transform3D"/>) and are picked up by <see cref="NavMesh3D.BakeAsync()"/>; as a bake input
/// (<see cref="NavGeometry.AddOffMeshLink"/>) they are world positions.
/// </summary>
/// <remarks>
/// Links are baked into the navmesh: after adding, moving or removing a link component, bake again (or rebuild the
/// tiles it touches with <see cref="NavMesh3D.RebuildTiles"/>). Agents report <see cref="NavAgentStatus.OnOffMeshLink"/>
/// while they cross one, so the game can play a jump or climb.
/// </remarks>
public struct NavOffMeshLink : IComponent
{
    /// <summary>Where the link starts. Must be within <see cref="Radius"/> of the navmesh.</summary>
    public Vector3 Start;

    /// <summary>Where the link ends. Must be within <see cref="Radius"/> of the navmesh.</summary>
    public Vector3 End;

    /// <summary>How far from the navmesh the endpoints may be, in meters. Defaults to 0.5.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>Whether agents may use it both ways. Defaults to true.</summary>
    public bool Bidirectional;

    /// <summary>The link's area, priced by <see cref="NavQueryFilter"/>. Defaults to <see cref="NavArea.Walkable"/>.</summary>
    public byte Area;

    /// <summary>The link's polygon flags, tested by <see cref="NavQueryFilter"/>. Defaults to 1.</summary>
    public ushort Flags;

    /// <summary>A two-way link with default radius, area and flags.</summary>
    public NavOffMeshLink()
    {
        Radius = 0.5f;
        Bidirectional = true;
        Area = NavArea.Walkable;
        Flags = 1;
    }

    /// <summary>A link from <paramref name="start"/> to <paramref name="end"/>.</summary>
    public NavOffMeshLink(Vector3 start, Vector3 end, bool bidirectional = true) : this()
    {
        Start = start;
        End = end;
        Bidirectional = bidirectional;
    }
}

/// <summary>The shape of a <see cref="NavObstacle"/>.</summary>
public enum NavObstacleShape
{
    /// <summary>A box of <see cref="NavObstacle.Size"/>, turned with the entity's yaw.</summary>
    Box,

    /// <summary>An upright cylinder of <see cref="NavObstacle.Radius"/> and <see cref="NavObstacle.Height"/>.</summary>
    Cylinder,
}

/// <summary>
/// A dynamic obstacle that carves a hole in the 3D navmesh: a door, a crate, a parked vehicle. Needs a
/// <see cref="Transforms.Transform3D"/>. Adding, moving (beyond <see cref="NavigationConfig.ObstacleMoveThreshold"/>),
/// turning or removing it rebuilds the navmesh tiles it touches on a background thread.
/// </summary>
/// <remarks>
/// Carving rebuilds tiles from the bake's source geometry, so it works on navmeshes baked at runtime and on loaded
/// <see cref="NavMeshData"/> saved with its source (the default). The hole grows by
/// <see cref="NavMeshSettings.AgentRadius"/>, like walls. Only yaw is used: obstacles stay upright.
/// </remarks>
public struct NavObstacle : IComponent
{
    /// <summary>The obstacle's footprint: a box or an upright cylinder.</summary>
    public NavObstacleShape Shape;

    /// <summary>The box's full size in meters. Defaults to 1×1×1.</summary>
    [ShowIf(nameof(Shape), NavObstacleShape.Box), Unit(FieldUnit.Meters)]
    public Vector3 Size;

    /// <summary>The cylinder's radius in meters. Defaults to 0.5.</summary>
    [ShowIf(nameof(Shape), NavObstacleShape.Cylinder), Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>The cylinder's height in meters. Defaults to 2.</summary>
    [ShowIf(nameof(Shape), NavObstacleShape.Cylinder), Range(0), Unit(FieldUnit.Meters)]
    public float Height;

    /// <summary>The shape's center relative to the entity, in meters.</summary>
    [Unit(FieldUnit.Meters)]
    public Vector3 Offset;

    /// <summary>A 1 m box obstacle.</summary>
    public NavObstacle()
    {
        Shape = NavObstacleShape.Box;
        Size = Vector3.One;
        Radius = 0.5f;
        Height = 2f;
    }

    /// <summary>A box obstacle of full size <paramref name="size"/>.</summary>
    public static NavObstacle Box(Vector3 size) => new() { Shape = NavObstacleShape.Box, Size = size };

    /// <summary>An upright cylinder obstacle.</summary>
    public static NavObstacle Cylinder(float radius, float height) => new() { Shape = NavObstacleShape.Cylinder, Radius = radius, Height = height };
}
