using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Raylib_cs;
using Yeti.Backend;
using RlMaterial = Raylib_cs.Material;
using RlMesh = Raylib_cs.Mesh;

namespace Yeti.Graphics;

/// <summary>
/// Mesh instancing settings: when many <see cref="MeshRenderer"/>s share a mesh and an equal material, they are drawn
/// with one instanced draw call per batch, in the lit pass and in every shadow pass. A resource added by
/// <see cref="Client.ClientPlugin"/>; change it at any time.
/// </summary>
/// <remarks>
/// <para><b>What batches.</b> Opaque renderers next to each other in the sorted draw order (they sort by shader, texture and
/// mesh) with the same mesh, shader, texture, emissive, unlit, shadow receiving and <see cref="MaterialUniforms"/>. Their
/// <see cref="Material.Albedo"/> may differ: it becomes a per-instance tint. Each renderer is still frustum culled on its
/// own, before batching. Transparent renderers are never batched: they keep their back-to-front order.</para>
/// <para><b>Shaders.</b> The built-in shaders support it. A surface shader's own <c>.vert</c> does when it includes
/// <c>yeti_vertex.glsl</c> (see <see cref="Lighting"/>) and positions vertices with its <c>yetiModelMatrix</c> and
/// <c>yetiClipPosition</c> (see <see cref="Shaders"/>); otherwise its renderers are drawn one by one.</para>
/// <para><b>Explicit instancing.</b> For thousands of objects that aren't entities (grass, debris, crowds of props),
/// draw them from a <see cref="Renderable3D"/> with <see cref="RenderPass.MeshInstanced"/>, or use
/// <see cref="MeshInstances"/>.</para>
/// </remarks>
public sealed class Instancing
{
    private int _minBatch = 2, _maxPerDraw = 16384;

    /// <summary>Whether <see cref="MeshRenderer"/>s are batched automatically. On by default. Off draws each one with its own call.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The fewest renderers that make an instanced draw (smaller runs draw one by one), 2..1024. Defaults to 2.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 2..1024.</exception>
    public int MinBatchSize
    {
        get => _minBatch;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 2);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1024);
            _minBatch = value;
        }
    }

    /// <summary>
    /// The most instances in one draw call, 64..1,048,576; bigger batches are split. It also caps the per-instance buffer
    /// (72 bytes an instance). Defaults to 16,384.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 64..1,048,576.</exception>
    public int MaxInstancesPerDraw
    {
        get => _maxPerDraw;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 64);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1 << 20);
            _maxPerDraw = value;
        }
    }
}

/// <summary>
/// Counts of the last frame's 3D draw work, for stats overlays and profiling. A resource added by
/// <see cref="Client.ClientPlugin"/>; reset at the start of each frame's rendering.
/// </summary>
public sealed class RenderStats
{
    /// <summary>Meshes drawn one per call (lit and shadow passes together).</summary>
    public int MeshDraws { get; internal set; }

    /// <summary>Instanced draw calls (lit and shadow passes together).</summary>
    public int InstancedDraws { get; internal set; }

    /// <summary>Instances drawn by those calls.</summary>
    public int Instances { get; internal set; }

    /// <summary>Shadow map tiles rendered: one per cascade, spot light and point light face.</summary>
    public int ShadowPasses { get; internal set; }

    /// <summary>Draw calls in all: <see cref="MeshDraws"/> + <see cref="InstancedDraws"/>.</summary>
    public int DrawCalls => MeshDraws + InstancedDraws;

    internal void Reset()
    {
        MeshDraws = 0;
        InstancedDraws = 0;
        Instances = 0;
        ShadowPasses = 0;
    }
}

/// <summary>
/// One instance in the per-instance buffer: the model matrix in System.Numerics (row-vector) order, which is GLSL's
/// column-major layout of the column-vector matrix, so it is uploaded as it is; then an RGBA8 tint; then the first bone
/// in the GPU-skinning bone texture (0 for static meshes; a float, exact for every offset the texture holds). 72 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct InstanceData
{
    public Matrix4x4 World;
    public uint Color;
    public float BoneOffset;

    public static uint Pack(Color c) => c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);

    public static uint Multiply(Color a, Color b) => Pack(new Color(
        (byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255)));
}

/// <summary>Pure helpers for instancing: culling instances against a frustum and bounding them. No GPU, no allocation.</summary>
internal static class InstanceMath
{
    /// <summary>
    /// An upper bound on how much a row-vector matrix stretches a direction: the Frobenius norm of its 3x3 part. Never
    /// smaller than the exact <see cref="RenderQueue3D.MaxScale"/> (at most √3 larger) and much cheaper, for per-instance culling.
    /// </summary>
    public static float ScaleBound(in Matrix4x4 m) => MathF.Sqrt(
        m.M11 * m.M11 + m.M12 * m.M12 + m.M13 * m.M13 +
        m.M21 * m.M21 + m.M22 * m.M22 + m.M23 * m.M23 +
        m.M31 * m.M31 + m.M32 * m.M32 + m.M33 * m.M33);

    /// <summary>
    /// Writes the instances of <paramref name="worlds"/> whose bounding sphere (the mesh's local
    /// <paramref name="center"/>/<paramref name="radius"/>, transformed) touches <paramref name="frustum"/> into
    /// <paramref name="output"/>, with their tint (white if <paramref name="tints"/> is empty, else by index, the last one
    /// repeating) multiplied by <paramref name="albedo"/>. Without <paramref name="cull"/>, writes them all. Returns how
    /// many were written (at most <c>output.Length</c>).
    /// </summary>
    public static int Cull(ReadOnlySpan<Matrix4x4> worlds, ReadOnlySpan<Color> tints, Color albedo, Vector3 center, float radius,
        in Frustum frustum, bool cull, Span<InstanceData> output)
    {
        var count = 0;
        var white = InstanceData.Pack(albedo);
        for (var i = 0; i < worlds.Length && count < output.Length; i++)
        {
            ref readonly var m = ref worlds[i];
            if (cull && !frustum.Intersects(Vector3.Transform(center, m), radius * ScaleBound(m))) continue;
            ref var o = ref output[count++];
            o.World = m;
            o.Color = tints.IsEmpty ? white : InstanceData.Multiply(tints[Math.Min(i, tints.Length - 1)], albedo);
        }
        return count;
    }

    /// <summary>The bounding sphere of every instance (mesh sphere <paramref name="center"/>/<paramref name="radius"/>, transformed).</summary>
    public static (Vector3 Center, float Radius) Bounds(ReadOnlySpan<Matrix4x4> worlds, Vector3 center, float radius)
    {
        if (worlds.IsEmpty) return (Vector3.Zero, 0f);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (ref readonly var m in worlds)
        {
            var c = Vector3.Transform(center, m);
            min = Vector3.Min(min, c);
            max = Vector3.Max(max, c);
        }
        var mid = (min + max) * 0.5f;
        var reach = 0f;
        foreach (ref readonly var m in worlds)
            reach = MathF.Max(reach, Vector3.Distance(Vector3.Transform(center, m), mid) + radius * ScaleBound(m));
        return (mid, reach);
    }

    /// <summary>Whether two materials' uniform blocks are the same (names, kinds, values and textures), without boxing.</summary>
    public static bool SameUniforms(in MaterialUniforms a, in MaterialUniforms b) =>
        Same(a.Uniform0, b.Uniform0) && Same(a.Uniform1, b.Uniform1) && Same(a.Uniform2, b.Uniform2) && Same(a.Uniform3, b.Uniform3);

    private static bool Same(in MaterialUniform a, in MaterialUniform b) =>
        a.Kind == b.Kind && string.Equals(a.Name, b.Name, StringComparison.Ordinal) && a.Value == b.Value && a.Texture.Id == b.Texture.Id;
}

/// <summary>
/// Draws one mesh many times with a per-instance stream, through rlgl (raylib's <c>DrawMeshInstanced</c> creates and
/// deletes a buffer each call and has no per-instance color): the raylib-era path, for the passes that still draw
/// through raylib (shadows, skinning, LOD, particles, impostors: S7b–S7d). Lit draws in a camera pass go through
/// <see cref="MeshDraw.DrawInstanced"/> instead. The instances go into the frame's transient ring (M19 S7a), the same
/// per-instance stream the device path binds; the attributes sit at fixed locations 10..15 that no mesh uses, and are
/// switched off again after each draw so the mesh's vertex array object stays as raylib expects.
/// </summary>
internal sealed unsafe class InstancedDrawer
{
    public const uint TransformLocation = 10, ColorLocation = 14, BoneOffsetLocation = 15;
    private static readonly int Stride = sizeof(InstanceData);

    private const int GlFloat = 0x1406, GlUnsignedByte = 0x1401;

    /// <summary>The material maps an instanced draw binds: the albedo texture (0) and the <see cref="MaterialUniforms"/> textures (1..4).</summary>
    private const int Maps = LitShader.LastUniformTextureMap + 1;


    /// <summary>
    /// Whether <paramref name="program"/> declares the instancing attributes where <see cref="InstancedDrawer"/> puts them
    /// and positions instances through them (see <see cref="SupportsLocations"/>).
    /// </summary>
    public static bool Supports(GpuProgram program) =>
        program.Ok && SupportsLocations(program.FindInput("instanceTransform"), program.Find("instancing"), program.Find("matView"),
            program.Find("matProjection"));

    /// <summary>
    /// The instancing check on a program's active locations: <c>instanceTransform</c> at <see cref="TransformLocation"/>,
    /// the <c>instancing</c> uniform, and <c>matView</c> and <c>matProjection</c>, which only
    /// <c>yetiClipPosition</c>'s instanced path reads. A <c>.vert</c> that includes yeti_vertex.glsl but writes
    /// <c>gl_Position = mvp * ...</c> itself leaves those two inactive (the GLSL compiler drops unused uniforms), and
    /// would draw every instance at the same place, so it isn't batched.
    /// </summary>
    internal static bool SupportsLocations(int instanceTransform, int instancing, int matView, int matProjection) =>
        instanceTransform == TransformLocation && instancing >= 0 && matView >= 0 && matProjection >= 0;

    /// <summary>Whether a skinned variant also reads the per-instance bone offset where <see cref="InstancedDrawer"/> puts it.</summary>
    public static bool SupportsSkinned(GpuProgram program) =>
        program.Ok && program.FindInput("instanceBoneOffset") == BoneOffsetLocation;

    /// <summary>
    /// Draws <paramref name="mesh"/> once per instance with <paramref name="material"/> (its shader, albedo color and
    /// maps 0..4, each on its own unit), in the current rlgl view and projection, with <paramref name="program"/> (the
    /// device program behind the material's shader).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void Draw(in RlMesh mesh, in RlMaterial material, GpuProgram program, ReadOnlySpan<InstanceData> instances)
    {
        if (instances.IsEmpty || mesh.VaoId == 0 || GpuInterop.Gl is not { } gl) return;
        gl.EnterRaylib(); // rlgl draws next (a no-op unless a device pass handed the context over)
        var shader = material.Shader;
        var vbo = Upload(gl, instances, out var offset);

        // What raylib's DrawMesh sets through shader.locs, by the same names; the samplers read their units already.
        var color = material.Maps[0].Color;
        var view = Rlgl.GetMatrixModelview();
        var projection = Rlgl.GetMatrixProjection();
        var instancing = program.Find("instancing", UniformType.Int);
        var w = program.Begin();
        w.Set(program.Find("colDiffuse", UniformType.Vec4), new Vector4(color.R, color.G, color.B, color.A) / 255f);
        w.Set(program.Find("matView", UniformType.Mat4), view);
        w.Set(program.Find("matProjection", UniformType.Mat4), projection);
        w.Set(program.Find("mvp", UniformType.Mat4), Raymath.MatrixMultiply(view, projection));
        w.Set(program.Find("matModel", UniformType.Mat4), Matrix4x4.Identity);
        w.Set(program.Find("matNormal", UniformType.Mat4), Matrix4x4.Identity);
        w.Set(instancing, 1);
        Rlgl.EnableShader(shader.Id);
        program.PushCurrent(w);

        for (var i = 0; i < Maps; i++)
        {
            var id = material.Maps[i].Texture.Id;
            if (id == 0) continue;
            Rlgl.ActiveTextureSlot(i);
            Rlgl.EnableTexture(id);
        }

        Rlgl.EnableVertexArray(mesh.VaoId);
        Rlgl.EnableVertexBuffer(vbo);
        for (uint c = 0; c < 4; c++)
        {
            Rlgl.SetVertexAttribute(TransformLocation + c, 4, GlFloat, false, Stride, offset + (int)c * 16);
            Rlgl.EnableVertexAttribute(TransformLocation + c);
            Rlgl.SetVertexAttributeDivisor(TransformLocation + c, 1);
        }
        Rlgl.SetVertexAttribute(ColorLocation, 4, GlUnsignedByte, true, Stride, offset + 64);
        Rlgl.EnableVertexAttribute(ColorLocation);
        Rlgl.SetVertexAttributeDivisor(ColorLocation, 1);
        Rlgl.SetVertexAttribute(BoneOffsetLocation, 1, GlFloat, false, Stride, offset + 68);
        Rlgl.EnableVertexAttribute(BoneOffsetLocation);
        Rlgl.SetVertexAttributeDivisor(BoneOffsetLocation, 1);

        if (GpuInterop.TryGet(mesh.VaoId, out var gpu) && gpu.IndexFormat == IndexFormat.UInt32)
            gl.DrawElementsForRaylib(gpu.IndexCount, IndexFormat.UInt32, instances.Length); // rlgl draws 16-bit indices only
        else if (mesh.Indices != null) Rlgl.DrawVertexArrayElementsInstanced(0, mesh.TriangleCount * 3, null, instances.Length);
        else Rlgl.DrawVertexArrayInstanced(0, mesh.VertexCount, instances.Length);

        // Leave the mesh's vertex array object as raylib set it up.
        for (uint c = 0; c <= 5; c++) // 10..15
        {
            Rlgl.SetVertexAttributeDivisor(TransformLocation + c, 0);
            Rlgl.DisableVertexAttribute(TransformLocation + c);
        }
        Rlgl.DisableVertexBuffer();
        Rlgl.DisableVertexArray();
        for (var i = 0; i < Maps; i++)
        {
            if (material.Maps[i].Texture.Id == 0) continue;
            Rlgl.ActiveTextureSlot(i);
            Rlgl.DisableTexture();
        }
        Rlgl.ActiveTextureSlot(0);
        var off = program.Begin();
        off.Set(instancing, 0); // the program's next plain DrawMesh uses matModel again
        program.PushCurrent(off);
        Rlgl.DisableShader();
    }

    /// <summary>
    /// Writes the instances into a slice of the frame's transient ring and makes them reach its GL buffer now (raylib
    /// binds that buffer itself); returns the buffer's GL id and the slice's offset in it.
    /// </summary>
    private static uint Upload(Yeti.Backend.Raylib.GlDevice gl, ReadOnlySpan<InstanceData> instances, out int offset)
    {
        var commands = gl.FrameCommands ?? throw new InvalidOperationException("Instanced draws happen inside a frame.");
        var slice = commands.Transient(instances.Length * Stride, BufferUsage.Vertex, out var data);
        MemoryMarshal.AsBytes(instances).CopyTo(data);
        gl.FlushTransientForRaylib(slice);
        offset = slice.Offset;
        return gl.GlId(slice.Buffer);
    }

    /// <summary>Nothing to free: the instance data lives in the frame's transient ring.</summary>
    public void Unload() { }
}

/// <summary>
/// A ready-made <see cref="Renderable3D"/> for many copies of one mesh that aren't entities (grass, rocks, crowds of
/// props): keep the transforms here and it draws them with <see cref="RenderPass.MeshInstanced"/>, culled per instance,
/// in the lit pass and the shadow passes. Register it with <see cref="RenderPipeline.Add(Renderable3D)"/>.
/// </summary>
/// <remarks>
/// The whole set is one renderable item with a bounding sphere around every instance (recomputed after a change), so
/// split huge fields into a few sets by area to let culling skip the far ones. Adding beyond the current capacity grows
/// the arrays (an allocation); <see cref="EnsureCapacity"/> reserves them up front. Main thread only.
/// </remarks>
public sealed class MeshInstances : Renderable3D
{
    private Matrix4x4[] _worlds;
    private Color[] _tints;
    private int _count;
    private bool _dirty = true;
    private Vector3 _center;
    private float _radius;
    private Meshes? _meshes;

    /// <summary>Creates an empty set drawing <paramref name="mesh"/> with <paramref name="material"/>.</summary>
    public MeshInstances(Mesh mesh, Material material, int capacity = 64)
    {
        Mesh = mesh;
        Material = material;
        _worlds = new Matrix4x4[Math.Max(1, capacity)];
        _tints = new Color[_worlds.Length];
    }

    /// <summary>The mesh every instance draws.</summary>
    public Mesh Mesh
    {
        get => _mesh;
        set
        {
            _mesh = value;
            _dirty = true;
        }
    }

    private Mesh _mesh;

    /// <summary>The material; its albedo multiplies each instance's tint. Alpha below 255 draws them in the transparent pass (unsorted among themselves).</summary>
    public Material Material { get; set; }

    /// <summary>Whether the instances cast shadows. On by default.</summary>
    public bool CastShadows { get; set; } = true;

    /// <summary>Whether shadows darken the instances. On by default.</summary>
    public bool ReceiveShadows { get; set; } = true;

    /// <summary>The <see cref="DrawOrder"/> layer (0..31) tested against <see cref="Camera3D.LayerMask"/>. 0 by default.</summary>
    public int Layer { get; set; }

    /// <summary>Whether the set draws at all. On by default.</summary>
    public bool Visible { get; set; } = true;

    /// <summary>How many instances there are.</summary>
    public int Count => _count;

    /// <summary>The instances' model matrices (System.Numerics order). After writing through it, call <see cref="MarkChanged"/>.</summary>
    public Span<Matrix4x4> Worlds => _worlds.AsSpan(0, _count);

    /// <summary>The instances' tints. Writing them needs no <see cref="MarkChanged"/>.</summary>
    public Span<Color> Tints => _tints.AsSpan(0, _count);

    /// <summary>Adds an instance and returns its index.</summary>
    public int Add(in Matrix4x4 world, Color tint)
    {
        if (_count == _worlds.Length) EnsureCapacity(_count * 2);
        _worlds[_count] = world;
        _tints[_count] = tint;
        _dirty = true;
        return _count++;
    }

    /// <summary>Adds an untinted (white) instance and returns its index.</summary>
    public int Add(in Matrix4x4 world) => Add(world, Color.White);

    /// <summary>Moves instance <paramref name="index"/>.</summary>
    public void Set(int index, in Matrix4x4 world)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)_count, nameof(index));
        _worlds[index] = world;
        _dirty = true;
    }

    /// <summary>Removes instance <paramref name="index"/> by moving the last one into its place.</summary>
    public void RemoveAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)_count, nameof(index));
        _count--;
        _worlds[index] = _worlds[_count];
        _tints[index] = _tints[_count];
        _dirty = true;
    }

    /// <summary>Removes every instance (keeps the capacity).</summary>
    public void Clear()
    {
        _count = 0;
        _dirty = true;
    }

    /// <summary>Makes room for <paramref name="capacity"/> instances.</summary>
    public void EnsureCapacity(int capacity)
    {
        if (capacity <= _worlds.Length) return;
        Array.Resize(ref _worlds, capacity);
        Array.Resize(ref _tints, capacity);
    }

    /// <summary>Recomputes the bounding sphere before the next frame (after editing <see cref="Worlds"/> in place).</summary>
    public void MarkChanged() => _dirty = true;

    /// <inheritdoc />
    protected internal override void Attach(App app) => _meshes = app.Resources.Get<Meshes>();

    /// <inheritdoc />
    protected internal override void Gather(RenderGather3D items)
    {
        if (!Visible || _count == 0 || _meshes == null || !_meshes.TryGet(Mesh.Id, out _, out var bounds)) return;
        var (center, radius) = Bounds(bounds);
        items.Add(0, center, radius, Layer, Material.IsTransparent, CastShadows && !Material.IsTransparent);
    }

    /// <summary>
    /// The set's bounding sphere for a mesh with <paramref name="meshBounds"/>, recomputed when the instances changed or
    /// the mesh's own bounds did (a hot reload of the mesh file keeps its handle but changes its shape).
    /// </summary>
    internal (Vector3 Center, float Radius) Bounds(BoundingSphere meshBounds)
    {
        if (_dirty || meshBounds != _meshBounds)
        {
            (_center, _radius) = InstanceMath.Bounds(Worlds, meshBounds.Center, meshBounds.Radius);
            _meshBounds = meshBounds;
            _dirty = false;
        }
        return (_center, _radius);
    }

    private BoundingSphere _meshBounds;

    /// <inheritdoc />
    protected internal override void Draw(ReadOnlySpan<int> items, RenderPass pass) =>
        pass.MeshInstanced(Mesh, Material, Worlds, Tints, ReceiveShadows);

    /// <inheritdoc />
    protected internal override void DrawShadows(ReadOnlySpan<int> items, RenderPass pass) =>
        pass.MeshInstanced(Mesh, Material, Worlds, default, ReceiveShadows);
}
