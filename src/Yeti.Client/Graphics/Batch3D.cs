// The shape functions are ported line for line from raylib 6.0's rmodels.c (DrawLine3D, DrawCube, DrawCubeWires,
// DrawSphereEx, DrawSphereWires, DrawGrid) and rlgl.h (rlColor3f), so that Yeti's 3D immediate drawing produces the same
// vertices as raylib's (D-073, M19 S7d). Altered from the original: translated to C#, drawing into Yeti's batch.
//
// Copyright (c) 2013-2026 Ramon Santamaria (@raysan5). zlib/libpng license:
//   This software is provided "as-is", without any express or implied warranty. In no event will the authors be held
//   liable for any damages arising from the use of this software.
//   Permission is granted to anyone to use this software for any purpose, including commercial applications, and to
//   alter it and redistribute it freely, subject to the following restrictions:
//     1. The origin of this software must not be misrepresented; you must not claim that you wrote the original
//        software. If you use this software in a product, an acknowledgment in the product documentation would be
//        appreciated but is not required.
//     2. Altered source versions must be plainly marked as such, and must not be misrepresented as being the original
//        software.
//     3. This notice may not be removed or altered from any source distribution.

using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>Where a 3D batch section draws: inside a 3D camera's open render pass, with its view.</summary>
/// <param name="Pass">The camera's pass (already open: the batch never begins or ends it).</param>
/// <param name="Viewport">The camera's viewport (GL window coordinates).</param>
/// <param name="Scissor">The camera's scissor, or null for none.</param>
/// <param name="Projection">rlgl's projection matrix (the camera's, flipped off-screen where the backend flips).</param>
/// <param name="Modelview">rlgl's modelview matrix (the camera's view).</param>
/// <param name="Cull">The camera's culling (back faces, front faces when the image is flipped).</param>
internal readonly record struct Batch3DTarget(RenderPassDesc Pass, RectI Viewport, RectI? Scissor, RlMatrix Projection, RlMatrix Modelview, CullMode Cull)
{
    /// <summary>The target for a camera open on the device (<see cref="MeshDraw.InCamera"/>): opens its section if none is.</summary>
    public static Batch3DTarget ForCamera(MeshDraw camera)
    {
        camera.EnsureSection();
        ref readonly var v = ref camera.View;
        return new Batch3DTarget(camera.Pass, v.Viewport, v.Scissor, RlMatrix.FromNumerics(v.Projection), RlMatrix.FromNumerics(v.View), v.Cull);
    }
}

/// <summary>
/// Yeti's 3D batcher on the GPU device (docs/design/backend-abstraction.md 2.6, D-073, M19 S7d): billboards, ribbons and
/// raylib's 3D debug shapes, batched like raylib's immediate mode. It is <see cref="Batch2D"/>'s rlgl batch with 3D
/// positions, so vertices, draw calls, flush points and uniforms are raylib's, drawn inside a 3D camera's render pass
/// with the camera's view, depth-tested, and with a depth write, culling and blend chosen per section.
/// </summary>
/// <remarks>
/// <para><b>Sections.</b> <see cref="Begin"/> starts drawing into a camera's open pass (<see cref="Batch3DTarget"/>);
/// <see cref="End"/> draws what is batched. Changing the depth state or the culling flushes (they are pipeline state),
/// as does a blend, texture-limit or shader change, exactly where raylib's batch flushed.</para>
/// <para>Main thread only; allocation-free once warmed up.</para>
/// </remarks>
internal sealed class Batch3D
{
    /// <summary>rlgl's primitive modes.</summary>
    public const int Lines = Batch2D.Lines, Triangles = Batch2D.Triangles, Quads = Batch2D.Quads;

    private readonly Batch2D _core;
    private Batch3DTarget _target;
    private DepthState _depth;
    private bool _twoSided, _active;

    /// <summary>
    /// Creates the batch on <paramref name="core"/>, the rlgl batch it draws through: the app's 2D batch (one batch and
    /// one default shader, as raylib has), which must not have a section open while this one does.
    /// </summary>
    public Batch3D(Batch2D core) => _core = core;

    /// <summary>The rlgl batch underneath (shared helpers that emit raylib's primitives, such as particle quads, write into it).</summary>
    public Batch2D Core => _core;

    /// <summary>Whether a section is open.</summary>
    public bool Active => _active;

    /// <summary>The open section's target.</summary>
    public ref readonly Batch3DTarget Target => ref _target;

    /// <summary>The depth state in effect.</summary>
    public DepthState Depth => _depth;

    /// <summary>Whether culling is off (both faces drawn).</summary>
    public bool TwoSided => _twoSided;

    /// <summary>Draw calls issued on the device so far (for tests and stats).</summary>
    public int DrawCalls => _core.DrawCalls;

    /// <summary>Flushes that drew something (for tests and stats).</summary>
    public int Flushes => _core.Flushes;

    /// <summary>The vertices batched since the last flush (for tests).</summary>
    internal ReadOnlySpan<Vertex2D> PendingVertices => _core.PendingVertices;

    // ------------------------------------------------------------------ sections

    /// <summary>
    /// Opens a section on <paramref name="target"/> with <paramref name="depth"/> (raylib's 3D mode: test and write; a
    /// transparent pass: test only), the camera's culling or none when <paramref name="twoSided"/>, and raylib's default
    /// blending. Ends a section that is open.
    /// </summary>
    public void Begin(in Batch3DTarget target, DepthState depth, bool twoSided = false)
    {
        if (_active) End();
        if (_core.Active) throw new InvalidOperationException("The 2D batch has a section open: end it before drawing with Batch3D.");
        _target = target;
        _depth = depth;
        _twoSided = twoSided;
        _active = true;
        Restart(Batch2D.Blend.Alpha, null);
    }

    /// <summary>Draws what is batched and closes the section (the camera's pass stays open).</summary>
    public void End()
    {
        if (!_active) return;
        _core.End();
        _active = false;
    }

    /// <summary>Sets the depth state (rlEnable/DisableDepthTest, rlEnable/DisableDepthMask): flushes when it changes.</summary>
    public void SetDepth(DepthState depth)
    {
        if (depth == _depth) return;
        _depth = depth;
        if (_active) Restart(_core.BlendMode, _core.Shader);
    }

    /// <summary>Turns culling off (true) or back to the camera's (false): flushes when it changes.</summary>
    public void SetTwoSided(bool twoSided)
    {
        if (twoSided == _twoSided) return;
        _twoSided = twoSided;
        if (_active) Restart(_core.BlendMode, _core.Shader);
    }

    /// <summary>Sets the blend state (rlSetBlendMode: flushes when it changes).</summary>
    public void SetBlend(in BlendState blend) => _core.SetBlend(blend);

    /// <summary>Draws with <paramref name="program"/>, or raylib's default shader for null (rlSetShader: flushes when it changes).</summary>
    public void SetShader(GpuProgram? program) => _core.SetShader(program);

    /// <summary>Draws what is batched now (rlDrawRenderBatchActive).</summary>
    public void Flush() => _core.Flush();

    /// <summary>Reopens the core section with the current pipeline state (the pending vertices are drawn first).</summary>
    private void Restart(BlendState blend, GpuProgram? shader)
    {
        var t = _target;
        _core.Begin(new Batch2DTarget(t.Pass, t.Viewport, t.Projection, t.Modelview, _twoSided ? CullMode.None : t.Cull, _depth, ExternalPass: true));
        _core.SetScissor(t.Scissor);
        _core.SetBlend(blend);
        _core.SetShader(shader);
    }

    // ------------------------------------------------------------------ billboards and ribbons

    /// <summary>
    /// A textured quad facing along <paramref name="axisX"/> × <paramref name="axisY"/> (the half extents of the texture's
    /// +u and -v in the world): corners top-left, bottom-left, bottom-right, top-right as raylib's billboards wind, so the
    /// quad faces the viewer when the axes are the camera's right and up. <paramref name="uv"/> is the texture rectangle
    /// (u0, v0, du, dv). A null texture draws with the default white one.
    /// </summary>
    public void Billboard(GpuTexture texture, Vector3 center, Vector3 axisX, Vector3 axisY, Vector4 uv, Color color) =>
        EmitBillboard(_core, texture, center, axisX, axisY, uv, color.R, color.G, color.B, color.A);

    /// <summary>
    /// <see cref="Billboard"/> into any rlgl batch (the 2D batch draws 2D particles the same way): rlCheckRenderBatchLimit,
    /// rlSetTexture, rlBegin(RL_QUADS), the colour, then the four corners with their texcoords.
    /// </summary>
    internal static void EmitBillboard(Batch2D batch, GpuTexture texture, Vector3 center, Vector3 axisX, Vector3 axisY, Vector4 uv, byte r, byte g, byte b, byte a)
    {
        var tl = center - axisX + axisY;
        var bl = center - axisX - axisY;
        var br = center + axisX - axisY;
        var tr = center + axisX + axisY;
        float u0 = uv.X, v0 = uv.Y, du = uv.Z, dv = uv.W;
        batch.CheckRenderBatchLimit(4);
        batch.SetTexture(texture); // a flush above resets it
        batch.BeginPrimitive(Quads);
        batch.SetColor(r, g, b, a);
        batch.TexCoord(u0, v0);
        batch.Vertex3(tl.X, tl.Y, tl.Z);
        batch.TexCoord(u0, v0 + dv);
        batch.Vertex3(bl.X, bl.Y, bl.Z);
        batch.TexCoord(u0 + du, v0 + dv);
        batch.Vertex3(br.X, br.Y, br.Z);
        batch.TexCoord(u0 + du, v0);
        batch.Vertex3(tr.X, tr.Y, tr.Z);
        batch.EndPrimitive();
    }

    /// <summary>
    /// One segment of a ribbon: the quad from edge A (<paramref name="aLeft"/>, <paramref name="aRight"/>, coloured
    /// <paramref name="aColor"/>, at texture u <paramref name="aU"/>) to edge B, the left side at v 0 and the right at
    /// v 1. Consecutive segments that share an edge form a strip without gaps.
    /// </summary>
    public void RibbonSegment(GpuTexture texture, Vector3 aLeft, Vector3 aRight, Color aColor, float aU, Vector3 bLeft, Vector3 bRight, Color bColor, float bU)
    {
        var b = _core;
        b.CheckRenderBatchLimit(4);
        b.SetTexture(texture);
        b.BeginPrimitive(Quads);
        b.SetColor(aColor); b.TexCoord(aU, 0f); b.Vertex3(aLeft.X, aLeft.Y, aLeft.Z);
        b.SetColor(bColor); b.TexCoord(bU, 0f); b.Vertex3(bLeft.X, bLeft.Y, bLeft.Z);
        b.SetColor(bColor); b.TexCoord(bU, 1f); b.Vertex3(bRight.X, bRight.Y, bRight.Z);
        b.SetColor(aColor); b.TexCoord(aU, 1f); b.Vertex3(aRight.X, aRight.Y, aRight.Z);
        b.EndPrimitive();
    }

    /// <summary>A ribbon through <paramref name="points"/> (in order): one <see cref="RibbonSegment"/> per consecutive pair.</summary>
    public void Ribbon(GpuTexture texture, ReadOnlySpan<RibbonPoint> points)
    {
        for (var i = 1; i < points.Length; i++)
        {
            ref readonly var a = ref points[i - 1];
            ref readonly var p = ref points[i];
            RibbonSegment(texture, a.Left, a.Right, a.Color, a.U, p.Left, p.Right, p.Color, p.U);
        }
    }

    /// <summary>A full-viewport quad given in clip space (-1..1) at z 0, white: for shaders that place it themselves (the sky).</summary>
    public void ClipQuad()
    {
        var b = _core;
        b.BeginPrimitive(Quads);
        b.SetColor(255, 255, 255, 255);
        b.Vertex3(-1f, -1f, 0f);
        b.Vertex3(1f, -1f, 0f);
        b.Vertex3(1f, 1f, 0f);
        b.Vertex3(-1f, 1f, 0f);
        b.EndPrimitive();
    }

    // ------------------------------------------------------------------ matrices

    /// <summary>rlPushMatrix: vertices are transformed on the CPU until the matching <see cref="PopMatrix"/>.</summary>
    public void PushMatrix() => _core.PushMatrix();

    /// <summary>rlPopMatrix.</summary>
    public void PopMatrix() => _core.PopMatrix();

    /// <summary>rlMultMatrixf with a System.Numerics matrix (its memory is the float array raylib reads).</summary>
    public void MultMatrix(in Matrix4x4 matrix) => _core.MultMatrix(RlMatrix.FromFloats(matrix));

    // ------------------------------------------------------------------ raylib's 3D shapes (rmodels.c)

    /// <summary>DrawLine3D.</summary>
    public void Line(Vector3 startPos, Vector3 endPos, Color color)
    {
        var b = _core;
        b.BeginPrimitive(Lines);
        b.SetColor(color);
        b.Vertex3(startPos.X, startPos.Y, startPos.Z);
        b.Vertex3(endPos.X, endPos.Y, endPos.Z);
        b.EndPrimitive();
    }

    /// <summary>DrawCubeV / DrawCube.</summary>
    public void Cube(Vector3 position, Vector3 size, Color color)
    {
        float width = size.X, height = size.Y, length = size.Z;
        var x = 0.0f;
        var y = 0.0f;
        var z = 0.0f;
        var b = _core;
        b.PushMatrix();
        b.Translate(position.X, position.Y, position.Z);
        b.BeginPrimitive(Triangles);
        b.SetColor(color);

        // Front face
        b.Normal(0.0f, 0.0f, 1.0f);
        b.Vertex3(x - width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z + length / 2);

        b.Vertex3(x + width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z + length / 2);

        // Back face
        b.Normal(0.0f, 0.0f, -1.0f);
        b.Vertex3(x - width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z - length / 2);

        b.Vertex3(x + width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z - length / 2);

        // Top face
        b.Normal(0.0f, 1.0f, 0.0f);
        b.Vertex3(x - width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z + length / 2);

        b.Vertex3(x + width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z + length / 2);

        // Bottom face
        b.Normal(0.0f, -1.0f, 0.0f);
        b.Vertex3(x - width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y - height / 2, z + length / 2);

        b.Vertex3(x + width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y - height / 2, z - length / 2);

        // Right face
        b.Normal(1.0f, 0.0f, 0.0f);
        b.Vertex3(x + width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z + length / 2);

        b.Vertex3(x + width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z + length / 2);

        // Left face
        b.Normal(-1.0f, 0.0f, 0.0f);
        b.Vertex3(x - width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z - length / 2);

        b.Vertex3(x - width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y - height / 2, z - length / 2);
        b.EndPrimitive();
        b.PopMatrix();
    }

    /// <summary>DrawCubeWiresV / DrawCubeWires.</summary>
    public void CubeWires(Vector3 position, Vector3 size, Color color)
    {
        float width = size.X, height = size.Y, length = size.Z;
        var x = 0.0f;
        var y = 0.0f;
        var z = 0.0f;
        var b = _core;
        b.PushMatrix();
        b.Translate(position.X, position.Y, position.Z);
        b.BeginPrimitive(Lines);
        b.SetColor(color);

        // Front face
        b.Vertex3(x - width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y - height / 2, z + length / 2);

        // Back face
        b.Vertex3(x - width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x - width / 2, y - height / 2, z - length / 2);

        // Top face
        b.Vertex3(x - width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y + height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y + height / 2, z - length / 2);

        // Bottom face
        b.Vertex3(x - width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x - width / 2, y - height / 2, z - length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z + length / 2);
        b.Vertex3(x + width / 2, y - height / 2, z - length / 2);
        b.EndPrimitive();
        b.PopMatrix();
    }

    /// <summary>DrawSphereEx (DrawSphere is 16 rings, 16 slices).</summary>
    public void Sphere(Vector3 centerPos, float radius, int rings, int slices, Color color)
    {
        var b = _core;
        b.PushMatrix();
        b.Translate(centerPos.X, centerPos.Y, centerPos.Z);
        b.Scale(radius, radius, radius);
        b.BeginPrimitive(Triangles);
        b.SetColor(color);

        var ringangle = RlMath.Deg2Rad * (180.0f / (rings + 1)); // Angle between latitudinal parallels
        var sliceangle = RlMath.Deg2Rad * (360.0f / slices); // Angle between longitudinal meridians

        var cosring = MathF.Cos(ringangle);
        var sinring = MathF.Sin(ringangle);
        var cosslice = MathF.Cos(sliceangle);
        var sinslice = MathF.Sin(sliceangle);

        Vector3 v0, v1;
        var v2 = new Vector3(0, 1, 0);
        var v3 = new Vector3(sinring, cosring, 0);

        for (var i = 0; i < rings + 1; i++)
        {
            for (var j = 0; j < slices; j++)
            {
                v0 = v2; // Rotate around y axis to set up vertices for next face
                v1 = v3;
                v2 = new Vector3(cosslice * v2.X - sinslice * v2.Z, v2.Y, sinslice * v2.X + cosslice * v2.Z); // Rotation matrix around y axis
                v3 = new Vector3(cosslice * v3.X - sinslice * v3.Z, v3.Y, sinslice * v3.X + cosslice * v3.Z);

                b.Normal(v0.X, v0.Y, v0.Z);
                b.Vertex3(v0.X, v0.Y, v0.Z);
                b.Normal(v3.X, v3.Y, v3.Z);
                b.Vertex3(v3.X, v3.Y, v3.Z);
                b.Normal(v1.X, v1.Y, v1.Z);
                b.Vertex3(v1.X, v1.Y, v1.Z);

                b.Normal(v0.X, v0.Y, v0.Z);
                b.Vertex3(v0.X, v0.Y, v0.Z);
                b.Normal(v2.X, v2.Y, v2.Z);
                b.Vertex3(v2.X, v2.Y, v2.Z);
                b.Normal(v3.X, v3.Y, v3.Z);
                b.Vertex3(v3.X, v3.Y, v3.Z);
            }

            v2 = v3; // Rotate around z axis to set up starting vertices for next ring
            v3 = new Vector3(cosring * v3.X + sinring * v3.Y, -sinring * v3.X + cosring * v3.Y, v3.Z); // Rotation matrix around z axis
        }
        b.EndPrimitive();
        b.PopMatrix();
    }

    /// <summary>DrawSphereWires.</summary>
    public void SphereWires(Vector3 centerPos, float radius, int rings, int slices, Color color)
    {
        var b = _core;
        b.PushMatrix();
        b.Translate(centerPos.X, centerPos.Y, centerPos.Z);
        b.Scale(radius, radius, radius);
        b.BeginPrimitive(Lines);
        b.SetColor(color);

        for (var i = 0; i < rings + 2; i++)
        {
            for (var j = 0; j < slices; j++)
            {
                SphereVertex(b, rings, slices, i, j);
                SphereVertex(b, rings, slices, i + 1, j + 1);

                SphereVertex(b, rings, slices, i + 1, j + 1);
                SphereVertex(b, rings, slices, i + 1, j);

                SphereVertex(b, rings, slices, i + 1, j);
                SphereVertex(b, rings, slices, i, j);
            }
        }
        b.EndPrimitive();
        b.PopMatrix();
    }

    /// <summary>
    /// DrawSphereWires' vertex for ring <paramref name="i"/>, slice <paramref name="j"/>:
    /// <c>cosf(DEG2RAD*(270 + (180.0f/(rings + 1))*i))*sinf(DEG2RAD*(360.0f*j/slices))</c>, and so on.
    /// </summary>
    private static void SphereVertex(Batch2D b, int rings, int slices, int i, int j)
    {
        var lat = RlMath.Deg2Rad * (270 + 180.0f / (rings + 1) * i);
        var lon = RlMath.Deg2Rad * (360.0f * j / slices);
        b.Vertex3(MathF.Cos(lat) * MathF.Sin(lon), MathF.Sin(lat), MathF.Cos(lat) * MathF.Cos(lon));
    }

    /// <summary>DrawGrid: <paramref name="slices"/> cells per side on the XZ plane, centred on the origin.</summary>
    public void Grid(int slices, float spacing)
    {
        var halfSlices = slices / 2;
        var b = _core;
        b.BeginPrimitive(Lines);
        for (var i = -halfSlices; i <= halfSlices; i++)
        {
            if (i == 0) Color3(b, 0.5f, 0.5f, 0.5f);
            else Color3(b, 0.75f, 0.75f, 0.75f);

            b.Vertex3((float)i * spacing, 0.0f, (float)-halfSlices * spacing);
            b.Vertex3((float)i * spacing, 0.0f, (float)halfSlices * spacing);

            b.Vertex3((float)-halfSlices * spacing, 0.0f, (float)i * spacing);
            b.Vertex3((float)halfSlices * spacing, 0.0f, (float)i * spacing);
        }
        b.EndPrimitive();
    }

    /// <summary>rlColor3f: <c>rlColor4ub((unsigned char)(x*255), ..., 255)</c>.</summary>
    private static void Color3(Batch2D b, float x, float y, float z) => b.SetColor((byte)(x * 255), (byte)(y * 255), (byte)(z * 255), 255);
}

/// <summary>One cross-section of a ribbon (<see cref="Batch3D.Ribbon"/>): its two edge points, colour and texture u.</summary>
/// <param name="Left">The edge drawn at texture v 0.</param>
/// <param name="Right">The edge drawn at texture v 1.</param>
/// <param name="Color">The colour at this cross-section.</param>
/// <param name="U">The texture u along the ribbon.</param>
internal readonly record struct RibbonPoint(Vector3 Left, Vector3 Right, Color Color, float U);
