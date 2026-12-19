namespace Yeti.Backend;

/// <summary>
/// raylib 6.0's primitive mesh generators (<c>GenMeshCube</c>, <c>GenMeshPlane</c>, <c>GenMeshSphere</c>,
/// <c>GenMeshCylinder</c>) ported to C#, so every backend builds the same vertex data on the CPU without a GPU context
/// (D-074). Sphere and cylinder go through a port of the par_shapes functions raylib calls, including its normal welding,
/// whose spatial sort is a port of the Microsoft C runtime's <c>qsort</c>: the vertex streams are byte for byte those of
/// raylib's Windows build.
/// </summary>
/// <remarks>
/// raylib's code is Copyright (c) 2013-2026 Ramon Santamaria (@raysan5), under the zlib/libpng licence. par_shapes is
/// Copyright (c) 2019 Philip Rideout, under the MIT licence. Both are provided "as-is", without any express or implied
/// warranty; altered versions are plainly marked as such, and these notices are kept.
/// </remarks>
internal static class MeshGen
{
    /// <summary>A shape as <see cref="IAssetImporters.GenerateMesh"/> documents its parameters.</summary>
    public static MeshData Generate(MeshPrimitive shape, float a, float b, float c, int i, int j) => shape switch
    {
        MeshPrimitive.Cube => Cube(a, b, c),
        MeshPrimitive.Sphere => Sphere(a, i, j),
        MeshPrimitive.Plane => Plane(a, b, i, j),
        _ => Cylinder(a, b, i),
    };

    /// <summary><c>GenMeshCube</c>: a box centred on the origin, four vertices per face, 16-bit indices.</summary>
    public static MeshData Cube(float width, float height, float length)
    {
        float[] vertices =
        [
            -width / 2, -height / 2, length / 2,
            width / 2, -height / 2, length / 2,
            width / 2, height / 2, length / 2,
            -width / 2, height / 2, length / 2,
            -width / 2, -height / 2, -length / 2,
            -width / 2, height / 2, -length / 2,
            width / 2, height / 2, -length / 2,
            width / 2, -height / 2, -length / 2,
            -width / 2, height / 2, -length / 2,
            -width / 2, height / 2, length / 2,
            width / 2, height / 2, length / 2,
            width / 2, height / 2, -length / 2,
            -width / 2, -height / 2, -length / 2,
            width / 2, -height / 2, -length / 2,
            width / 2, -height / 2, length / 2,
            -width / 2, -height / 2, length / 2,
            width / 2, -height / 2, -length / 2,
            width / 2, height / 2, -length / 2,
            width / 2, height / 2, length / 2,
            width / 2, -height / 2, length / 2,
            -width / 2, -height / 2, -length / 2,
            -width / 2, -height / 2, length / 2,
            -width / 2, height / 2, length / 2,
            -width / 2, height / 2, -length / 2,
        ];
        float[] texcoords =
        [
            0, 0, 1, 0, 1, 1, 0, 1,
            1, 0, 1, 1, 0, 1, 0, 0,
            0, 1, 0, 0, 1, 0, 1, 1,
            1, 1, 0, 1, 0, 0, 1, 0,
            1, 0, 1, 1, 0, 1, 0, 0,
            0, 0, 1, 0, 1, 1, 0, 1,
        ];
        float[] normals =
        [
            0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1,
            0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1,
            0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0,
            0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0,
            1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0,
            -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0,
        ];
        var indices = new ushort[36];
        for (int i = 0, k = 0; i < 36; i += 6, k++)
        {
            indices[i] = (ushort)(4 * k);
            indices[i + 1] = (ushort)(4 * k + 1);
            indices[i + 2] = (ushort)(4 * k + 2);
            indices[i + 3] = (ushort)(4 * k);
            indices[i + 4] = (ushort)(4 * k + 2);
            indices[i + 5] = (ushort)(4 * k + 3);
        }
        return new MeshData { VertexCount = 24, TriangleCount = 12, Vertices = vertices, TexCoords = texcoords, Normals = normals, Indices = indices };
    }

    /// <summary><c>GenMeshPlane</c>: a grid in XZ centred on the origin, facing +Y, <paramref name="resX"/>×<paramref name="resZ"/> cells.</summary>
    public static MeshData Plane(float width, float length, int resX, int resZ)
    {
        resX++;
        resZ++;
        var vertexCount = resX * resZ; // vertices are shared by the faces
        if (resX <= 0 || resZ <= 0) return new MeshData(); // raylib allocates nonsense here

        var vertices = new float[vertexCount * 3];
        for (var z = 0; z < resZ; z++)
        {
            var zPos = ((float)z / (resZ - 1) - 0.5f) * length;
            for (var x = 0; x < resX; x++)
            {
                var xPos = ((float)x / (resX - 1) - 0.5f) * width;
                var v = (x + z * resX) * 3;
                vertices[v] = xPos;
                vertices[v + 1] = 0;
                vertices[v + 2] = zPos;
            }
        }
        var normals = new float[vertexCount * 3];
        for (var n = 0; n < vertexCount; n++) normals[n * 3 + 1] = 1;
        var texcoords = new float[vertexCount * 2];
        for (var v = 0; v < resZ; v++)
        {
            for (var u = 0; u < resX; u++)
            {
                texcoords[(u + v * resX) * 2] = (float)u / (resX - 1);
                texcoords[(u + v * resX) * 2 + 1] = (float)v / (resZ - 1);
            }
        }
        var numFaces = (resX - 1) * (resZ - 1);
        var indices = new ushort[numFaces * 6];
        var t = 0;
        for (var face = 0; face < numFaces; face++)
        {
            var i = face + face / (resX - 1); // the face's lower left corner
            indices[t++] = (ushort)(i + resX);
            indices[t++] = (ushort)(i + 1);
            indices[t++] = (ushort)i;
            indices[t++] = (ushort)(i + resX);
            indices[t++] = (ushort)(i + resX + 1);
            indices[t++] = (ushort)(i + 1);
        }
        return new MeshData
        {
            VertexCount = vertexCount, TriangleCount = numFaces * 2, Vertices = vertices, TexCoords = texcoords, Normals = normals,
            Indices = numFaces > 0 ? indices : null, // raylib's empty allocation reads back as none
        };
    }

    /// <summary>
    /// <c>GenMeshSphere</c>: par_shapes' parametric sphere (<paramref name="slices"/> around, <paramref name="rings"/> from
    /// pole to pole) scaled to <paramref name="radius"/>, unindexed, with welded smooth normals; empty below 3×3.
    /// </summary>
    public static MeshData Sphere(float radius, int rings, int slices)
    {
        if (rings < 3 || slices < 3) return new MeshData();
        var sphere = ParShapes.CreateParametric(ParShapes.SphereFn, slices, rings);
        ParShapes.RemoveDegenerate(sphere, 0f); // raylib sets the degenerate-triangle epsilon to 0 first
        ParShapes.Scale(sphere, radius, radius, radius);
        return Flatten(sphere);
    }

    /// <summary>
    /// <c>GenMeshCylinder</c>: par_shapes' cylinder (8 stacks) along +Y from 0 to <paramref name="height"/>, with a disk cap
    /// at each end, unindexed; empty below 3 slices.
    /// </summary>
    public static MeshData Cylinder(float radius, float height, int slices)
    {
        if (slices < 3) return new MeshData();
        const float pi = 3.14159265358979323846f; // raylib's PI
        const float deg2Rad = pi / 180.0f;
        ReadOnlySpan<float> xAxis = [1, 0, 0];
        ReadOnlySpan<float> yAxis = [0, 1, 0];

        var cylinder = ParShapes.CreateParametric(ParShapes.CylinderFn, slices, 8);
        ParShapes.Scale(cylinder, radius, radius, height);
        ParShapes.Rotate(cylinder, -pi / 2.0f, xAxis);

        var capTop = ParShapes.CreateDisk(radius, slices, [0, 0, 0], [0, 0, 1]);
        capTop.Tcoords = new float[2 * capTop.NPoints];
        ParShapes.Rotate(capTop, -pi / 2.0f, xAxis);
        ParShapes.Rotate(capTop, 90 * deg2Rad, yAxis);
        ParShapes.Translate(capTop, 0, height, 0);

        var capBottom = ParShapes.CreateDisk(radius, slices, [0, 0, 0], [0, 0, -1]);
        capBottom.Tcoords = new float[2 * capBottom.NPoints];
        Array.Fill(capBottom.Tcoords, 0.95f);
        ParShapes.Rotate(capBottom, pi / 2.0f, xAxis);
        ParShapes.Rotate(capBottom, -90 * deg2Rad, yAxis);

        ParShapes.Merge(cylinder, capTop);
        ParShapes.Merge(cylinder, capBottom);
        return Flatten(cylinder);
    }

    /// <summary>raylib's copy of a par_shapes mesh: one vertex per triangle corner.</summary>
    private static MeshData Flatten(ParShapes.Mesh m)
    {
        var count = m.NTriangles * 3;
        var vertices = new float[count * 3];
        var normals = new float[count * 3];
        var texcoords = new float[count * 2];
        for (var k = 0; k < count; k++)
        {
            var p = m.Triangles[k];
            vertices[k * 3] = m.Points[p * 3];
            vertices[k * 3 + 1] = m.Points[p * 3 + 1];
            vertices[k * 3 + 2] = m.Points[p * 3 + 2];
            normals[k * 3] = m.Normals![p * 3];
            normals[k * 3 + 1] = m.Normals[p * 3 + 1];
            normals[k * 3 + 2] = m.Normals[p * 3 + 2];
            texcoords[k * 2] = m.Tcoords![p * 2];
            texcoords[k * 2 + 1] = m.Tcoords[p * 2 + 1];
        }
        return new MeshData { VertexCount = count, TriangleCount = m.NTriangles, Vertices = vertices, TexCoords = texcoords, Normals = normals };
    }

    /// <summary>
    /// The par_shapes functions raylib's generators use, as raylib compiles them (16-bit indices), operation for operation:
    /// <c>PAR_PI</c> is a double, so some angles round through double, as in C.
    /// </summary>
    internal static class ParShapes
    {
        private const double ParPi = 3.14159265359;
        private const float EpsilonWeldedNormals = 0.001f;

        /// <summary>A par_shapes mesh: points, 16-bit triangles and optional normals and texture coordinates.</summary>
        internal sealed class Mesh
        {
            public int NPoints;
            public float[] Points = [];
            public int NTriangles;
            public ushort[] Triangles = [];
            public float[]? Normals;
            public float[]? Tcoords;
        }

        /// <summary>A parametric surface: (u, v) in [0, 1]² to a point.</summary>
        internal delegate void ParametricFn(float u, float v, Span<float> xyz);

        /// <summary><c>par_shapes__sphere</c>.</summary>
        public static void SphereFn(float u, float v, Span<float> xyz)
        {
            var phi = (float)(u * ParPi);
            var theta = (float)(v * 2 * ParPi);
            xyz[0] = MathF.Cos(theta) * MathF.Sin(phi);
            xyz[1] = MathF.Sin(theta) * MathF.Sin(phi);
            xyz[2] = MathF.Cos(phi);
        }

        /// <summary><c>par_shapes__cylinder</c>.</summary>
        public static void CylinderFn(float u, float v, Span<float> xyz)
        {
            var theta = (float)(v * 2 * ParPi);
            xyz[0] = MathF.Sin(theta);
            xyz[1] = MathF.Cos(theta);
            xyz[2] = u;
        }

        /// <summary><c>par_shapes_create_parametric</c>, with welded normals.</summary>
        public static Mesh CreateParametric(ParametricFn fn, int slices, int stacks)
        {
            var mesh = new Mesh { NPoints = (slices + 1) * (stacks + 1) };
            mesh.Points = new float[3 * mesh.NPoints];
            Span<float> xyz = stackalloc float[3];
            var p = 0;
            for (var stack = 0; stack < stacks + 1; stack++)
            {
                var u = (float)stack / stacks;
                for (var slice = 0; slice < slices + 1; slice++)
                {
                    var v = (float)slice / slices;
                    fn(u, v, xyz);
                    mesh.Points[p++] = xyz[0];
                    mesh.Points[p++] = xyz[1];
                    mesh.Points[p++] = xyz[2];
                }
            }
            mesh.Tcoords = new float[2 * mesh.NPoints];
            var t = 0;
            for (var stack = 0; stack < stacks + 1; stack++)
            {
                var u = (float)stack / stacks;
                for (var slice = 0; slice < slices + 1; slice++)
                {
                    mesh.Tcoords[t++] = u;
                    mesh.Tcoords[t++] = (float)slice / slices;
                }
            }
            mesh.NTriangles = 2 * slices * stacks;
            mesh.Triangles = new ushort[3 * mesh.NTriangles];
            var vi = 0;
            var f = 0;
            for (var stack = 0; stack < stacks; stack++)
            {
                for (var slice = 0; slice < slices; slice++)
                {
                    var next = slice + 1;
                    mesh.Triangles[f++] = (ushort)(vi + slice + slices + 1);
                    mesh.Triangles[f++] = (ushort)(vi + next);
                    mesh.Triangles[f++] = (ushort)(vi + slice);
                    mesh.Triangles[f++] = (ushort)(vi + slice + slices + 1);
                    mesh.Triangles[f++] = (ushort)(vi + next + slices + 1);
                    mesh.Triangles[f++] = (ushort)(vi + next);
                }
                vi += slices + 1;
            }
            ComputeWeldedNormals(mesh);
            return mesh;
        }

        /// <summary><c>par_shapes_create_disk</c>: a fan around <paramref name="center"/> facing <paramref name="normal"/>.</summary>
        public static Mesh CreateDisk(float radius, int slices, ReadOnlySpan<float> center, ReadOnlySpan<float> normal)
        {
            var mesh = new Mesh { NPoints = slices + 1 };
            mesh.Points = new float[3 * mesh.NPoints];
            var p = 3; // the centre is (0, 0, 0)
            for (var i = 0; i < slices; i++)
            {
                var theta = (float)(i * ParPi * 2 / slices);
                mesh.Points[p++] = (float)(radius * Math.Cos(theta));
                mesh.Points[p++] = (float)(radius * Math.Sin(theta));
                mesh.Points[p++] = 0;
            }
            Span<float> n = [normal[0], normal[1], normal[2]];
            Normalize3(n);
            mesh.Normals = new float[3 * mesh.NPoints];
            for (var i = 0; i < mesh.NPoints; i++)
            {
                mesh.Normals[i * 3] = n[0];
                mesh.Normals[i * 3 + 1] = n[1];
                mesh.Normals[i * 3 + 2] = n[2];
            }
            mesh.NTriangles = slices;
            mesh.Triangles = new ushort[3 * slices];
            for (var i = 0; i < slices; i++)
            {
                mesh.Triangles[i * 3] = 0;
                mesh.Triangles[i * 3 + 1] = (ushort)(1 + i);
                mesh.Triangles[i * 3 + 2] = (ushort)(1 + (i + 1) % slices);
            }
            Span<float> k = [0, 0, -1];
            Span<float> axis = stackalloc float[3];
            Cross3(axis, n, k);
            Normalize3(axis);
            Rotate(mesh, (float)Math.Acos(n[2]), axis);
            Translate(mesh, center[0], center[1], center[2]);
            return mesh;
        }

        /// <summary><c>par_shapes_translate</c>.</summary>
        public static void Translate(Mesh m, float x, float y, float z)
        {
            var points = m.Points;
            for (var i = 0; i < m.NPoints; i++)
            {
                points[i * 3] += x;
                points[i * 3 + 1] += y;
                points[i * 3 + 2] += z;
            }
        }

        /// <summary><c>par_shapes_rotate</c>: points and normals about <paramref name="axis"/>.</summary>
        public static void Rotate(Mesh mesh, float radians, ReadOnlySpan<float> axis)
        {
            var s = MathF.Sin(radians);
            var c = MathF.Cos(radians);
            float x = axis[0], y = axis[1], z = axis[2];
            var xy = x * y;
            var yz = y * z;
            var zx = z * x;
            var oneMinusC = 1.0f - c;
            float c00 = x * x * oneMinusC + c, c01 = xy * oneMinusC + z * s, c02 = zx * oneMinusC - y * s;
            float c10 = xy * oneMinusC - z * s, c11 = y * y * oneMinusC + c, c12 = yz * oneMinusC + x * s;
            float c20 = zx * oneMinusC + y * s, c21 = yz * oneMinusC - x * s, c22 = z * z * oneMinusC + c;
            Apply(mesh.Points);
            if (mesh.Normals != null) Apply(mesh.Normals);

            void Apply(float[] v)
            {
                for (var i = 0; i < mesh.NPoints; i++)
                {
                    var o = i * 3;
                    var px = c00 * v[o] + c10 * v[o + 1] + c20 * v[o + 2];
                    var py = c01 * v[o] + c11 * v[o + 1] + c21 * v[o + 2];
                    var pz = c02 * v[o] + c12 * v[o + 1] + c22 * v[o + 2];
                    v[o] = px;
                    v[o + 1] = py;
                    v[o + 2] = pz;
                }
            }
        }

        /// <summary><c>par_shapes_scale</c>: points, and normals by the inverse scale when it isn't uniform.</summary>
        public static void Scale(Mesh m, float x, float y, float z)
        {
            var points = m.Points;
            for (var i = 0; i < m.NPoints; i++)
            {
                points[i * 3] *= x;
                points[i * 3 + 1] *= y;
                points[i * 3 + 2] *= z;
            }
            var n = m.Normals;
            if (n == null || (x == y && y == z)) return;
            bool xZero = x == 0, yZero = y == 0, zZero = z == 0;
            if (!xZero && !yZero && !zZero)
            {
                x = 1.0f / x;
                y = 1.0f / y;
                z = 1.0f / z;
            }
            else
            {
                x = xZero && !yZero && !zZero ? 1 : 0;
                y = yZero && !xZero && !zZero ? 1 : 0;
                z = zZero && !xZero && !yZero ? 1 : 0;
            }
            for (var i = 0; i < m.NPoints; i++)
            {
                var v = n.AsSpan(i * 3, 3);
                v[0] *= x;
                v[1] *= y;
                v[2] *= z;
                Normalize3(v);
            }
        }

        /// <summary><c>par_shapes_merge</c> (the source is dropped afterwards, as <c>par_shapes_merge_and_free</c> does).</summary>
        public static void Merge(Mesh dst, Mesh src)
        {
            var offset = (ushort)dst.NPoints;
            var npoints = dst.NPoints + src.NPoints;
            var points = new float[3 * npoints];
            dst.Points.AsSpan(0, 3 * dst.NPoints).CopyTo(points);
            src.Points.AsSpan(0, 3 * src.NPoints).CopyTo(points.AsSpan(3 * dst.NPoints));
            dst.Points = points;
            dst.NPoints = npoints;
            if (src.Normals != null || dst.Normals != null)
            {
                var normals = new float[3 * npoints];
                dst.Normals?.AsSpan(0, Math.Min(dst.Normals.Length, 3 * offset)).CopyTo(normals);
                src.Normals?.AsSpan(0, 3 * src.NPoints).CopyTo(normals.AsSpan(3 * offset));
                dst.Normals = normals;
            }
            if (src.Tcoords != null || dst.Tcoords != null)
            {
                var tcoords = new float[2 * npoints];
                dst.Tcoords?.AsSpan(0, Math.Min(dst.Tcoords.Length, 2 * offset)).CopyTo(tcoords);
                src.Tcoords?.AsSpan(0, 2 * src.NPoints).CopyTo(tcoords.AsSpan(2 * offset));
                dst.Tcoords = tcoords;
            }
            var ntriangles = dst.NTriangles + src.NTriangles;
            var triangles = new ushort[3 * ntriangles];
            dst.Triangles.AsSpan(0, 3 * dst.NTriangles).CopyTo(triangles);
            for (var i = 0; i < 3 * src.NTriangles; i++) triangles[3 * dst.NTriangles + i] = (ushort)(offset + src.Triangles[i]);
            dst.Triangles = triangles;
            dst.NTriangles = ntriangles;
        }

        /// <summary><c>par_shapes_remove_degenerate</c>: drops triangles whose doubled area is below <paramref name="minArea"/>·2.</summary>
        public static void RemoveDegenerate(Mesh mesh, float minArea)
        {
            var triangles = new ushort[mesh.NTriangles * 3];
            var count = 0;
            var minCpLen2 = minArea * 2 * (minArea * 2);
            Span<float> next = stackalloc float[3], prev = stackalloc float[3], cp = stackalloc float[3];
            for (var f = 0; f < mesh.NTriangles; f++)
            {
                var src = mesh.Triangles.AsSpan(f * 3, 3);
                var pa = mesh.Points.AsSpan(3 * src[0], 3);
                Sub(next, mesh.Points.AsSpan(3 * src[1], 3), pa);
                Sub(prev, mesh.Points.AsSpan(3 * src[2], 3), pa);
                Cross3(cp, next, prev);
                var cpLen2 = Dot3(cp, cp);
                if (cpLen2 >= minCpLen2)
                {
                    src.CopyTo(triangles.AsSpan(count * 3));
                    count++;
                }
            }
            mesh.NTriangles = count;
            mesh.Triangles = triangles;
        }

        /// <summary><c>par_shapes__compute_welded_normals</c>: smooth normals of the mesh with its nearby points welded.</summary>
        private static void ComputeWeldedNormals(Mesh m)
        {
            var weldMap = new ushort[m.NPoints];
            var welded = Weld(m, EpsilonWeldedNormals, weldMap);
            ComputeNormals(welded);
            var normals = new float[m.NPoints * 3];
            for (var i = 0; i < m.NPoints; i++)
            {
                var d = weldMap[i];
                normals[i * 3] = welded.Normals![d * 3];
                normals[i * 3 + 1] = welded.Normals[d * 3 + 1];
                normals[i * 3 + 2] = welded.Normals[d * 3 + 2];
            }
            m.Normals = normals;
        }

        /// <summary><c>par_shapes_compute_normals</c>: area-weighted vertex normals.</summary>
        private static void ComputeNormals(Mesh m)
        {
            var normals = new float[m.NPoints * 3];
            Span<float> next = stackalloc float[3], prev = stackalloc float[3], cp = stackalloc float[3];
            for (var f = 0; f < m.NTriangles; f++)
            {
                int a = m.Triangles[f * 3], b = m.Triangles[f * 3 + 1], c = m.Triangles[f * 3 + 2];
                var pa = m.Points.AsSpan(3 * a, 3);
                var pb = m.Points.AsSpan(3 * b, 3);
                var pc = m.Points.AsSpan(3 * c, 3);
                Sub(next, pb, pa);
                Sub(prev, pc, pa);
                Cross3(cp, next, prev);
                Add(normals.AsSpan(3 * a, 3), cp);
                Sub(next, pc, pb);
                Sub(prev, pa, pb);
                Cross3(cp, next, prev);
                Add(normals.AsSpan(3 * b, 3), cp);
                Sub(next, pa, pc);
                Sub(prev, pb, pc);
                Cross3(cp, next, prev);
                Add(normals.AsSpan(3 * c, 3), cp);
            }
            for (var p = 0; p < m.NPoints; p++) Normalize3(normals.AsSpan(p * 3, 3));
            m.Normals = normals;
        }

        /// <summary>
        /// <c>par_shapes_weld</c>: a copy with points closer than <paramref name="epsilon"/> merged (found through a 20³
        /// grid after a spatial sort); <paramref name="weldMap"/> gets each original point's welded index.
        /// </summary>
        private static Mesh Weld(Mesh mesh, float epsilon, ushort[] weldMap)
        {
            var clone = new Mesh
            {
                NPoints = mesh.NPoints, Points = (float[])mesh.Points.Clone(), NTriangles = mesh.NTriangles, Triangles = (ushort[])mesh.Triangles.Clone(),
            };
            const int gridSize = 20;
            const float maxCell = gridSize - 1;
            Span<float> aabb = stackalloc float[6];
            ComputeAabb(clone, aabb);
            var scaleX = aabb[3] == aabb[0] ? 1.0f : maxCell / (aabb[3] - aabb[0]);
            var scaleY = aabb[4] == aabb[1] ? 1.0f : maxCell / (aabb[4] - aabb[1]);
            var scaleZ = aabb[5] == aabb[2] ? 1.0f : maxCell / (aabb[5] - aabb[2]);
            Translate(clone, -aabb[0], -aabb[1], -aabb[2]);
            Scale(clone, scaleX, scaleY, scaleZ);
            var sortMap = new ushort[mesh.NPoints];
            SortPoints(clone, gridSize, sortMap);
            for (var i = 0; i < mesh.NPoints; i++) weldMap[i] = (ushort)i;
            WeldPoints(clone, gridSize, epsilon, weldMap);
            var newMap = new ushort[mesh.NPoints];
            for (var i = 0; i < mesh.NPoints; i++) newMap[i] = weldMap[sortMap[i]];
            newMap.CopyTo(weldMap, 0);
            Scale(clone, (float)(1.0 / scaleX), (float)(1.0 / scaleY), (float)(1.0 / scaleZ));
            Translate(clone, aabb[0], aabb[1], aabb[2]);
            return clone;
        }

        private static void ComputeAabb(Mesh m, Span<float> aabb)
        {
            var p = m.Points;
            aabb[0] = aabb[3] = p[0];
            aabb[1] = aabb[4] = p[1];
            aabb[2] = aabb[5] = p[2];
            for (var i = 1; i < m.NPoints; i++)
            {
                for (var c = 0; c < 3; c++)
                {
                    var v = p[i * 3 + c];
                    aabb[c] = v > aabb[c] ? aabb[c] : v;             // PAR_MIN
                    aabb[c + 3] = v > aabb[c + 3] ? v : aabb[c + 3]; // PAR_MAX
                }
            }
        }

        private static int GridIndex(float[] points, int point, int gridSize) =>
            (int)points[point * 3] + gridSize * (int)points[point * 3 + 1] + gridSize * gridSize * (int)points[point * 3 + 2];

        /// <summary><c>par_shapes__sort_points</c>: reorders the points by grid cell; <paramref name="sortMap"/> ends up old → new.</summary>
        private static void SortPoints(Mesh mesh, int gridSize, ushort[] sortMap)
        {
            for (var i = 0; i < mesh.NPoints; i++) sortMap[i] = (ushort)i;
            var points = mesh.Points;
            MsvcQsort(sortMap.AsSpan(0, mesh.NPoints), (a, b) =>
            {
                var i0 = GridIndex(points, a, gridSize);
                var i1 = GridIndex(points, b, gridSize);
                return i0 < i1 ? -1 : i0 > i1 ? 1 : 0;
            });
            var newPoints = new float[mesh.NPoints * 3];
            var invMap = new ushort[mesh.NPoints];
            for (var i = 0; i < mesh.NPoints; i++)
            {
                invMap[sortMap[i]] = (ushort)i;
                points.AsSpan(3 * sortMap[i], 3).CopyTo(newPoints.AsSpan(3 * i));
            }
            mesh.Points = newPoints;
            var newIndices = new ushort[mesh.NTriangles * 3];
            for (var i = 0; i < mesh.NTriangles * 3; i++) newIndices[i] = invMap[mesh.Triangles[i]];
            mesh.Triangles = newIndices;
            invMap.CopyTo(sortMap, 0);
        }

        /// <summary><c>par_shapes__weld_points</c> on spatially sorted points.</summary>
        private static void WeldPoints(Mesh mesh, int gridSize, float epsilon, ushort[] weldMap)
        {
            // Each bin holds 1 + its first point (0: empty); the points are sorted, so a bin's points follow each other.
            var bins = new ushort[gridSize * gridSize * gridSize];
            var prevBin = -1;
            for (var p = 0; p < mesh.NPoints; p++)
            {
                var bin = GridIndex(mesh.Points, p, gridSize);
                if (bin != prevBin) bins[bin] = (ushort)(1 + p);
                prevBin = bin;
            }

            Span<int> nearby = stackalloc int[8];
            Span<int> minP = stackalloc int[3], maxP = stackalloc int[3];
            var removed = 0;
            for (var p = 0; p < mesh.NPoints; p++)
            {
                if (weldMap[p] != p) continue; // welded already
                var pt = mesh.Points.AsSpan(p * 3, 3);
                var nbins = 0;
                for (var c = 0; c < 3; c++)
                {
                    minP[c] = (int)(pt[c] - epsilon);
                    maxP[c] = (int)(pt[c] + epsilon);
                }
                for (var i = minP[0]; i <= maxP[0]; i++)
                {
                    for (var j = minP[1]; j <= maxP[1]; j++)
                    {
                        for (var k = minP[2]; k <= maxP[2]; k++)
                        {
                            var binIndex = i + gridSize * j + gridSize * gridSize * k;
                            if (bins[binIndex] > 0)
                            {
                                if (nbins == 8) break; // "Epsilon value is too large."
                                nearby[nbins++] = binIndex;
                            }
                        }
                    }
                }
                for (var b = 0; b < nbins; b++)
                {
                    var binIndex = nearby[b];
                    var nindex = bins[binIndex] - 1;
                    while (true)
                    {
                        if (nindex != p && weldMap[nindex] == nindex)
                        {
                            var that = mesh.Points.AsSpan(nindex * 3, 3);
                            float dx = that[0] - pt[0], dy = that[1] - pt[1], dz = that[2] - pt[2];
                            var dist2 = dx * dx + dy * dy + dz * dz;
                            if (dist2 < epsilon)
                            {
                                weldMap[nindex] = (ushort)p;
                                removed++;
                            }
                        }
                        if (++nindex >= mesh.NPoints) break;
                        if (GridIndex(mesh.Points, nindex, gridSize) != binIndex) break;
                    }
                }
            }

            // Condense the points and remap the weld map to the condensed indices.
            var npoints = mesh.NPoints - removed;
            var newPoints = new float[3 * npoints];
            var condensed = new ushort[mesh.NPoints];
            var ci = 0;
            for (var p = 0; p < mesh.NPoints; p++)
            {
                if (weldMap[p] == p)
                {
                    mesh.Points.AsSpan(p * 3, 3).CopyTo(newPoints.AsSpan(ci * 3));
                    condensed[p] = (ushort)ci++;
                }
                else condensed[p] = condensed[weldMap[p]];
            }
            condensed.CopyTo(weldMap, 0);
            mesh.Points = newPoints;
            mesh.NPoints = npoints;

            // Remap the triangles, dropping the ones welding made degenerate.
            var t = mesh.Triangles;
            var count = 0;
            for (var i = 0; i < mesh.NTriangles; i++)
            {
                var a = weldMap[t[i * 3]];
                var b = weldMap[t[i * 3 + 1]];
                var c = weldMap[t[i * 3 + 2]];
                if (a != b && a != c && b != c)
                {
                    t[count * 3] = a;
                    t[count * 3 + 1] = b;
                    t[count * 3 + 2] = c;
                    count++;
                }
            }
            mesh.NTriangles = count;
        }

        private static float Dot3(ReadOnlySpan<float> a, ReadOnlySpan<float> b) => b[0] * a[0] + b[1] * a[1] + b[2] * a[2];

        private static void Cross3(Span<float> result, ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        {
            var x = a[1] * b[2] - a[2] * b[1];
            var y = a[2] * b[0] - a[0] * b[2];
            var z = a[0] * b[1] - a[1] * b[0];
            result[0] = x;
            result[1] = y;
            result[2] = z;
        }

        /// <summary><c>copy3</c> then <c>subtract3</c>: result = a − b.</summary>
        private static void Sub(Span<float> result, ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        {
            result[0] = a[0] - b[0];
            result[1] = a[1] - b[1];
            result[2] = a[2] - b[2];
        }

        private static void Add(Span<float> result, ReadOnlySpan<float> a)
        {
            result[0] += a[0];
            result[1] += a[1];
            result[2] += a[2];
        }

        /// <summary><c>par_shapes__normalize3</c>: the length goes through a double square root, as in C.</summary>
        private static void Normalize3(Span<float> v)
        {
            var lsqr = (float)Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
            if (lsqr > 0)
            {
                var s = 1.0f / lsqr;
                v[0] *= s;
                v[1] *= s;
                v[2] *= s;
            }
        }
    }

    /// <summary>
    /// The Microsoft C runtime's <c>qsort</c> (median-of-three quicksort, selection sort at 8 or fewer elements), which
    /// raylib's Windows build sorts par_shapes' points with. It isn't stable, and points in the same grid cell compare
    /// equal, so their order (and with it which point a weld keeps) depends on this exact algorithm.
    /// </summary>
    internal static void MsvcQsort(Span<ushort> items, Func<ushort, ushort, int> compare)
    {
        const int cutoff = 8;
        if (items.Length < 2) return;
        Span<int> loStack = stackalloc int[64];
        Span<int> hiStack = stackalloc int[64];
        var sp = 0;
        var lo = 0;
        var hi = items.Length - 1;
        while (true)
        {
            var size = hi - lo + 1;
            if (size <= cutoff) ShortSort(items, lo, hi, compare);
            else
            {
                var mid = lo + size / 2;
                if (compare(items[lo], items[mid]) > 0) Swap(items, lo, mid);
                if (compare(items[lo], items[hi]) > 0) Swap(items, lo, hi);
                if (compare(items[mid], items[hi]) > 0) Swap(items, mid, hi);
                var loGuy = lo;
                var hiGuy = hi;
                while (true)
                {
                    if (mid > loGuy)
                    {
                        do loGuy++;
                        while (loGuy < mid && compare(items[loGuy], items[mid]) <= 0);
                    }
                    if (mid <= loGuy)
                    {
                        do loGuy++;
                        while (loGuy <= hi && compare(items[loGuy], items[mid]) <= 0);
                    }
                    do hiGuy--;
                    while (hiGuy > mid && compare(items[hiGuy], items[mid]) > 0);
                    if (hiGuy < loGuy) break;
                    Swap(items, loGuy, hiGuy);
                    if (mid == hiGuy) mid = loGuy;
                }
                hiGuy++;
                if (mid < hiGuy)
                {
                    do hiGuy--;
                    while (hiGuy > mid && compare(items[hiGuy], items[mid]) == 0);
                }
                if (mid >= hiGuy)
                {
                    do hiGuy--;
                    while (hiGuy > lo && compare(items[hiGuy], items[mid]) == 0);
                }
                if (hiGuy - lo >= hi - loGuy)
                {
                    if (lo < hiGuy)
                    {
                        loStack[sp] = lo;
                        hiStack[sp++] = hiGuy;
                    }
                    if (loGuy < hi)
                    {
                        lo = loGuy;
                        continue;
                    }
                }
                else
                {
                    if (loGuy < hi)
                    {
                        loStack[sp] = loGuy;
                        hiStack[sp++] = hi;
                    }
                    if (lo < hiGuy)
                    {
                        hi = hiGuy;
                        continue;
                    }
                }
            }
            if (--sp < 0) return;
            lo = loStack[sp];
            hi = hiStack[sp];
        }

        static void ShortSort(Span<ushort> items, int lo, int hi, Func<ushort, ushort, int> compare)
        {
            while (hi > lo)
            {
                var max = lo;
                for (var p = lo + 1; p <= hi; p++)
                    if (compare(items[p], items[max]) > 0) max = p;
                Swap(items, max, hi);
                hi--;
            }
        }

        static void Swap(Span<ushort> items, int a, int b)
        {
            if (a != b) (items[a], items[b]) = (items[b], items[a]);
        }
    }
}
