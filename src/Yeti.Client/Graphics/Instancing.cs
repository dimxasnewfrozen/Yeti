using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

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

    /// <summary>
    /// The 3D cameras lit from light clusters this frame (<see cref="Lighting.Clustered"/>): 0 on the uniform
    /// path (clustered lighting off, not allowed by the quality tier, or not supported by the device).
    /// </summary>
    public int ClusteredViews { get; internal set; }

    /// <summary>The point and spot lights sent to the light clusters this frame.</summary>
    public int ClusteredLights { get; internal set; }

    /// <summary>
    /// The 3D cameras that drew volumetric fog this frame (<see cref="Lighting.VolumetricFog"/>): 0 while it is
    /// off, not allowed by the quality tier, or not supported by the device (the distance fog then).
    /// </summary>
    public int FogViews { get; internal set; }

    /// <summary>
    /// Draws made as GPU-culled meshlets this frame (<see cref="MeshletRendering"/>; counted in
    /// <see cref="MeshDraws"/> or <see cref="InstancedDraws"/> too): 0 where meshlets are off or unsupported.
    /// </summary>
    public int MeshletDraws { get; internal set; }

    /// <summary>Meshlets those draws handed to the task shader (once per instance), before culling.</summary>
    public long MeshletsSubmitted { get; internal set; }

    /// <summary>
    /// Of <see cref="MeshletsSubmitted"/>, those outside the view frustum, by the CPU reference of the task shader's test;
    /// counted only with <see cref="MeshletRendering.CpuStatistics"/> (the GPU's own counts would need a readback).
    /// </summary>
    public long MeshletsFrustumCulled { get; internal set; }

    /// <summary>Of <see cref="MeshletsSubmitted"/>, those facing away (normal cone), counted only with <see cref="MeshletRendering.CpuStatistics"/>.</summary>
    public long MeshletsConeCulled { get; internal set; }

    /// <summary>
    /// Hi-Z pyramids built for meshlet occlusion culling this frame (<see cref="MeshletRendering.OcclusionCulling"/>):
    /// one per camera that drew meshlets (two where decals split its opaque work), each followed by a late meshlet pass.
    /// </summary>
    public int MeshletOcclusionPasses { get; internal set; }

    /// <summary>Reads the GPU's meshlet counters of the last frame (<see cref="MeshletRendering.GpuStatistics"/>), outside a frame; null without them.</summary>
    internal Func<long[]?>? ReadMeshletCounters { get; set; }

    /// <summary>Draw calls in all: <see cref="MeshDraws"/> + <see cref="InstancedDraws"/>.</summary>
    public int DrawCalls => MeshDraws + InstancedDraws;

    internal void Reset()
    {
        MeshletDraws = 0;
        MeshletOcclusionPasses = 0;
        MeshletsSubmitted = MeshletsFrustumCulled = MeshletsConeCulled = 0;
        ClusteredViews = 0;
        ClusteredLights = 0;
        FogViews = 0;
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
/// Which programs instance: the per-instance stream (<see cref="InstanceData"/>, drawn by
/// <see cref="MeshDraw.DrawInstanced"/>) sits at fixed locations 10..15 that no mesh uses (<see cref="MeshGpu.InstanceStream"/>).
/// </summary>
internal sealed class InstancedDrawer
{
    public const uint TransformLocation = AttributeLocations.InstanceTransform, ColorLocation = AttributeLocations.InstanceColor,
        BoneOffsetLocation = AttributeLocations.InstanceBoneOffset;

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
    protected internal override void Attach(App app)
    {
        _meshes = app.Resources.Get<Meshes>();
        app.Resources.TryGet(out _materials);
    }

    /// <inheritdoc />
    protected internal override void Gather(RenderGather3D items)
    {
        if (!Visible || _count == 0 || _meshes == null || !_meshes.TryGet(Mesh.Id, out _, out var bounds)) return;
        var (center, radius) = Bounds(bounds);
        var transparent = Materials.Resolve(_materials, Material, ref _scratch).IsTransparent;
        items.Add(0, center, radius, Layer, transparent, CastShadows && !transparent);
    }

    private Materials? _materials;
    private Material _scratch;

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
