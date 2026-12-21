using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// M23 A6c (D-077 A6 answer 2): mesh draws on v2 programs on the full tier. A program with a v2 twin
/// (<see cref="GpuProgram.V2"/>: the built-in lit and shadow shaders) drawn through a command list that can draw v2
/// programs (<see cref="ICommandListV2"/>: the frame recorder on the native device) writes one draw record in a per-frame
/// storage arena carved from the frame ring (<see cref="RecordArena"/>) and draws with two words of push constants naming
/// it; lit programs read the view's lighting from set 1's uniform block, the view constants, set once per pass and view
/// (design D4: set 1 holds the frame and view constants). Textures, samplers, the light
/// clusters and the fog are heap indices in the draw record, so there are no per-draw texture bindings, uniform pushes or
/// descriptor writes; the camera's resources other passes write are declared once per section (<see cref="ICommandListV2.UseHeap"/>).
/// Everything else (the portable tier, custom user shaders, terrain, foliage) keeps the v1 path.
/// </summary>
internal sealed partial class MeshDraw
{
    private readonly RecordArena _drawArena = new(LitInterface2.DrawLayout.Size);
    private ICommandListV2? _v2;
    private bool _v2Declared, _v2CameraDirty = true;
    private readonly int[] _cameraTextures = new int[LitInterface2.Units], _cameraSamplers = new int[LitInterface2.Units];
    private readonly int[] _cameraBuffers = new int[LitInterface2.Buffers];
    private int _cameraFog, _cameraWins;
    private Vector4 _fragCoordFlip = new(1, 0, 0, 0);
    private readonly HeapUse[] _heapUses = new HeapUse[12];
    private int _heapUseCount;
    private readonly byte[] _push = new byte[LitInterface2.PushBytes];
    private readonly byte[] _record = new byte[LitInterface2.DrawLayout.Size]; // built here, copied into the ring at once
    private V2Twin? _passView; // the twin whose view constants the open pass has, and their version
    private int _passViewVersion;

    private static readonly int OffMvp = LitInterface2.DrawLayout.OffsetOf("mvp"), OffModel = LitInterface2.DrawLayout.OffsetOf("matModel"),
        OffNormal = LitInterface2.DrawLayout.OffsetOf("matNormal"), OffView = LitInterface2.DrawLayout.OffsetOf("matView"),
        OffProjection = LitInterface2.DrawLayout.OffsetOf("matProjection"), OffColor = LitInterface2.DrawLayout.OffsetOf("colDiffuse"),
        OffFlip = LitInterface2.DrawLayout.OffsetOf("yetiFragCoordFlip"), OffMotion = LitInterface2.DrawLayout.OffsetOf("yetiMotion"),
        OffInstancing = LitInterface2.DrawLayout.OffsetOf("instancing"), OffFog = LitInterface2.DrawLayout.OffsetOf("yetiFogImage"),
        OffTextures = LitInterface2.DrawLayout.OffsetOf("yetiTextures"), OffSamplers = LitInterface2.DrawLayout.OffsetOf("yetiSamplers"),
        OffBuffers = LitInterface2.DrawLayout.OffsetOf("yetiBuffers");

    /// <summary>
    /// What an unbound v1 unit reads in a v2 draw: a 1×1 (0, 0, 0, 1) texture, as an unbound GL or SDL3 unit does (set by
    /// <see cref="LitShader"/> when it compiles v2 twins); default: the heap's slot 0 (white).
    /// </summary>
    public GpuTexture V2Black { get; set; }

    /// <summary>Mesh draws made with v2 programs (tests and stats).</summary>
    public int V2Draws { get; private set; }

    /// <summary>The open camera's command list (M23 A6d: for transient vertex data of a custom v2 draw), or null outside a camera.</summary>
    public ICommandList? CameraCommands => _inCamera ? _cmd : null;

    /// <summary>Whether the open camera's list draws v2 programs (the native full tier): programs with a v2 twin take the v2 path there.</summary>
    public bool DrawsV2 => _v2 != null;

    /// <summary>The draw record arena (tests).</summary>
    internal RecordArena DrawArena => _drawArena;

    /// <summary>A camera or atlas begins on <paramref name="cmd"/>: whether its draws can use v2 twins, and where its window rows count from.</summary>
    private void BeginV2(ICommandList cmd, bool onWindow, int targetHeight)
    {
        _v2 = cmd is ICommandListV2 { DrawsV2: true } v2 ? v2 : null;
        // yetiFragCoord counts the window's rows from its bottom, as on GL (the native v1 conventions' yetiFragCoordFlip).
        _fragCoordFlip = onWindow ? new Vector4(-1f, targetHeight, 0, 0) : new Vector4(1f, 0f, 0, 0);
        _v2CameraDirty = true;
        _v2Declared = false;
        _passView = null;
    }

    /// <summary>The camera's v2-side resources changed (shadow maps, IBL, clusters, fog, reflections, last frame's bones).</summary>
    private void CameraChangedV2()
    {
        _v2CameraDirty = true;
        _v2Declared = false;
    }

    /// <summary>The program's v2 twin and the list to draw it through, when this draw takes the v2 path.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool UsesV2(GpuProgram program, out V2Twin twin)
    {
        twin = program.V2!;
        return twin != null && _v2 != null;
    }

    /// <summary>The v2 pipeline for a v1 description: the twin's program, the full tier's depth compare, and the winding v1's flipped passes give it.</summary>
    /// <remarks>
    /// v2 programs draw through an upright viewport onto the same rows v1 programs' flipped viewport puts them on, and the
    /// device inverts their front face (<see cref="GpuConventions2"/>); flipping <see cref="PipelineDesc.FrontCcw"/> here
    /// makes the native front face, and so the culled faces and <c>gl_FrontFacing</c>, the same as the v1 twin's.
    /// </remarks>
    private GpuPipeline Pipeline2(V2Twin twin, in PipelineDesc v1) =>
        _v2!.Device2.GetPipeline2(v1 with
        {
            Shader = twin.Shader,
            FrontCcw = !v1.FrontCcw,
            Depth = v1.Depth with { Compare = GpuConventions2.Full.DepthCompare(v1.Depth.Compare) },
        });

    /// <summary>Recomputes the camera's heap indices (unbound units read the black texture) and the heap uses to declare.</summary>
    private void PrepareCameraV2()
    {
        var device = _v2!.Device2;
        var black = V2Black.IsNull ? device.V1.White : V2Black;
        var blackIndex = (int)device.HeapIndexOf(black).Value;
        var blackSampler = (int)device.SamplerHeapIndexOf(black).Value;
        Array.Fill(_cameraTextures, blackIndex);
        Array.Fill(_cameraSamplers, blackSampler);
        _heapUseCount = 0;
        _cameraWins = 0;
        if (!_depthOnly)
        {
            // As BindTextures binds them for v1 draws: the atlases, the IBL, and (G-buffer cameras) the motion data, last
            // frame's bones and reflections.
            CameraTexture(device, TextureUnits.ShadowMap, _shadowMap);
            CameraTexture(device, TextureUnits.LocalShadowMap, _localShadowMap);
            CameraTexture(device, TextureUnits.Ibl, _ibl);
            if (!_shadowMap.IsNull) _cameraWins |= 1 << TextureUnits.ShadowMap;
            if (!_localShadowMap.IsNull) _cameraWins |= 1 << TextureUnits.LocalShadowMap;
            if (!_ibl.IsNull) _cameraWins |= 1 << TextureUnits.Ibl;
            if (_gbuffer)
            {
                CameraTexture(device, TextureUnits.PreviousBones, _previousBones);
                CameraTexture(device, TextureUnits.MotionData, _motionData);
            }
            CameraTexture(device, TextureUnits.Ssr, _ssr);
        }
        Array.Clear(_cameraBuffers);
        _cameraFog = 0;
        if (!_depthOnly && !_clusterCells.IsNull)
        {
            _cameraBuffers[LitInterface2.ClusterLightsBuffer] = CameraBuffer(device, _clusterLights);
            _cameraBuffers[LitInterface2.ClusterCellsBuffer] = CameraBuffer(device, _clusterCells);
            _cameraBuffers[LitInterface2.ClusterIndicesBuffer] = CameraBuffer(device, _clusterIndices);
        }
        if (!_depthOnly && !_fogHeader.IsNull)
        {
            _cameraBuffers[LitInterface2.FogHeaderBuffer] = CameraBuffer(device, _fogHeader);
            if (!_fogVolume.IsNull)
            {
                _cameraFog = (int)device.HeapIndexOf(_fogVolume).Value;
                _heapUses[_heapUseCount++] = HeapUse.Sampled(_fogVolume);
            }
        }
        _v2CameraDirty = false;
    }

    private void CameraTexture(IGpuDevice2 device, int unit, GpuTexture texture)
    {
        if (texture.IsNull) return;
        _cameraTextures[unit] = (int)device.HeapIndexOf(texture).Value;
        _cameraSamplers[unit] = (int)device.SamplerHeapIndexOf(texture).Value;
        _heapUses[_heapUseCount++] = HeapUse.Sampled(texture);
    }

    private int CameraBuffer(IGpuDevice2 device, GpuBuffer buffer)
    {
        if (buffer.IsNull) return 0;
        _heapUses[_heapUseCount++] = HeapUse.Read(buffer);
        var index = device.HeapIndexOf(buffer);
        return index.IsValid ? (int)index.Value : 0;
    }

    /// <summary>
    /// Writes one v2 draw's record and push constants and binds its pipeline, streams and indices: what
    /// <see cref="DrawWith"/>, <see cref="DrawInstanced"/> share. <paramref name="instanced"/> draws take their model matrix
    /// from the instance stream (bound by the caller after <paramref name="nextSlot"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private ICommandList BeginV2Draw(V2Twin twin, GpuProgram program, MeshGpu mesh, in PipelineDesc v1, in Matrix4x4 transform, Color albedo,
        ReadOnlySpan<TextureBinding> textures, bool skinned, bool instanced, out int nextSlot)
    {
        if (!Active) throw new InvalidOperationException("MeshDraw needs a camera on the device (MeshDraw.Active).");
        OpenSection();
        var cmd = _cmd!;
        var list = _v2!;
        var device = list.Device2;
        if (_v2CameraDirty) PrepareCameraV2();
        if (!_v2Declared)
        {
            // Once per section: the resources earlier passes of the frame wrote (the graph's barriers need them declared).
            list.UseHeap(_heapUses.AsSpan(0, _heapUseCount));
            _v2Declared = true;
        }
        cmd.BindPipeline(Pipeline2(twin, v1));
        nextSlot = mesh.Bind(_slices, skinned);
        cmd.BindVertexBuffers(0, _slices.AsSpan(0, nextSlot));
        if (mesh.IndexCount > 0 && !mesh.Indices.IsNull)
            cmd.BindIndexBuffer(new BufferSlice(mesh.Indices, 0, mesh.IndexCount * (mesh.IndexFormat == IndexFormat.UInt16 ? 2 : 4)), mesh.IndexFormat);

        var data = _record.AsSpan();
        FillRecord(twin, program, device, data, transform, albedo, textures, skinned, instanced);
        var draw = _drawArena.Write(cmd, device, _device!.Frame, data);

        if (twin.Kind == V2ProgramKind.Lit) ViewConstants(twin, program, list);
        var push = MemoryMarshal.Cast<byte, uint>(_push.AsSpan());
        push[LitInterface2.DrawBufferWord] = draw.Buffer.Value;
        push[LitInterface2.DrawIndexWord] = draw.Index;
        list.PushConstants(_push);
        V2Draws++;
        return cmd;
    }

    /// <summary>
    /// Fills the mesh record's members of <paramref name="data"/> (a record of <paramref name="twin"/>'s layout, which
    /// starts with them): the matrices, the colour, the values copied from the v1 block (all the family copies), the row
    /// flip, the motion slot, the fog and the heap indices of the camera's and the draw's textures and buffers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private void FillRecord(V2Twin twin, GpuProgram program, IGpuDevice2 device, Span<byte> data, in Matrix4x4 transform, Color albedo,
        ReadOnlySpan<TextureBinding> textures, bool skinned, bool instanced)
    {
        data.Clear();
        ref readonly var projection = ref _view.Projection; // v1's matrices: the pass's depth range stores them reversed
        if (instanced)
        {
            Matrix(data, OffMvp, RaylibMath.Multiply(_view.View, projection));
            Matrix(data, OffModel, Matrix4x4.Identity);
            Matrix(data, OffNormal, Matrix4x4.Identity);
        }
        else
        {
            var (model, mvp, normal) = RaylibMath.MeshMatrices(transform, _view.View, projection, twin.Kind == V2ProgramKind.Lit);
            Matrix(data, OffMvp, mvp);
            Matrix(data, OffModel, model);
            Matrix(data, OffNormal, normal);
        }
        Matrix(data, OffView, _view.View);
        Matrix(data, OffProjection, projection);
        MemoryMarshal.Write(data[OffColor..], new Vector4(albedo.R / 255f, albedo.G / 255f, albedo.B / 255f, albedo.A / 255f));
        twin.Draw.Copy(program.Block, data); // the surface's values, as LitProgram and DepthShaders wrote them
        MemoryMarshal.Write(data[OffFlip..], in _fragCoordFlip);
        MemoryMarshal.Write(data[OffInstancing..], instanced ? 1 : 0);
        var motion = !_gbuffer || _depthOnly
            ? new Int4(-1, -1, -1, 0)
            : new Int4(_motionView, _motion && !instanced ? _previousSlot : -1, _motion && skinned && !instanced && !_previousBones.IsNull ? _previousBoneOffset : -1, 0);
        MemoryMarshal.Write(data[OffMotion..], in motion);
        MemoryMarshal.Write(data[OffFog..], _cameraFog);

        var units = MemoryMarshal.Cast<byte, int>(data.Slice(OffTextures, LitInterface2.Units * 4));
        var samplers = MemoryMarshal.Cast<byte, int>(data.Slice(OffSamplers, LitInterface2.Units * 4));
        _cameraTextures.CopyTo(units);
        _cameraSamplers.CopyTo(samplers);
        foreach (var t in textures)
        {
            if ((uint)t.Unit >= LitInterface2.Units || t.Texture.IsNull) continue;
            // The atlases and the IBL are the camera's when it has them (bound after the draw's own textures on v1, so they win there too).
            if ((_cameraWins & (1 << t.Unit)) != 0) continue;
            units[t.Unit] = (int)device.HeapIndexOf(t.Texture).Value;
            samplers[t.Unit] = (int)(t.Sampler.IsNull ? device.SamplerHeapIndexOf(t.Texture) : device.HeapIndexOf(t.Sampler)).Value;
        }
        _cameraBuffers.CopyTo(MemoryMarshal.Cast<byte, int>(data.Slice(OffBuffers, LitInterface2.Buffers * 4)));
    }

    // ---------------------------------------------------------------- custom geometry (M23 A6d: terrain chunks)

    private V2Twin? _customTwin;
    private GpuProgram? _customProgram;
    private RecordRef _customRecord;
    private byte[] _customData = [];
    private readonly byte[] _customPush = new byte[LitInterface2.TerrainPushBytes];
    private readonly List<(V2DrawInterface Interface, RecordArena Arena)> _arenas = [];

    /// <summary>The record arena of <paramref name="family"/>'s draw records (the mesh family's is <see cref="DrawArena"/>).</summary>
    internal RecordArena ArenaFor(V2DrawInterface family)
    {
        if (ReferenceEquals(family, LitInterface2.Mesh)) return _drawArena;
        foreach (var (f, arena) in _arenas)
            if (ReferenceEquals(f, family)) return arena;
        var created = new RecordArena(family.Layout.Size);
        _arenas.Add((family, created));
        return created;
    }

    /// <summary>
    /// The v2 counterpart of <see cref="BindCustom"/> (M23 A6d): when <paramref name="program"/> has a v2 twin and the open
    /// camera's list draws v2 programs, binds the twin's pipeline for <paramref name="pipeline"/> (see <see cref="Pipeline2"/>),
    /// <paramref name="streams"/> from slot 0 and the indices, declares the camera's heap resources, and returns true; the
    /// caller then writes a record (<see cref="CustomRecordV2"/>) and draws (<see cref="DrawCustomV2(int, int, uint, uint)"/>). False: nothing is
    /// bound, draw with <see cref="BindCustom"/>.
    /// </summary>
    public bool BindCustomV2(GpuProgram program, in PipelineDesc pipeline, ReadOnlySpan<BufferSlice> streams, BufferSlice indices, IndexFormat format)
    {
        if (!UsesV2(program, out var twin)) return false;
        if (!Active) throw new InvalidOperationException("MeshDraw needs a camera on the device (MeshDraw.Active).");
        OpenSection();
        var cmd = _cmd!;
        var list = _v2!;
        if (_v2CameraDirty) PrepareCameraV2();
        if (!_v2Declared)
        {
            list.UseHeap(_heapUses.AsSpan(0, _heapUseCount));
            _v2Declared = true;
        }
        cmd.BindPipeline(Pipeline2(twin, pipeline));
        cmd.BindVertexBuffers(0, streams);
        if (!indices.Buffer.IsNull) cmd.BindIndexBuffer(indices, format);
        _customTwin = twin;
        _customProgram = program;
        _customRecord = RecordRef.None;
        return true;
    }

    /// <summary>
    /// Writes the draw record of the next <see cref="DrawCustomV2(int, int, uint, uint)"/> draws (after <see cref="BindCustomV2"/>): the program's
    /// current block values (what the caller wrote, <see cref="GpuProgram.Stage"/>), the camera's matrices and resources,
    /// and <paramref name="textures"/> by their v1 units; and the view constants for a lit program. Once per change of the
    /// values (a terrain instance), not per draw.
    /// </summary>
    public void CustomRecordV2(ReadOnlySpan<TextureBinding> textures)
    {
        var twin = _customTwin ?? throw new InvalidOperationException("No custom v2 draw is bound (BindCustomV2).");
        var program = _customProgram!;
        var device = _v2!.Device2;
        var size = twin.DrawInterface.Layout.Size;
        if (_customData.Length != size) _customData = new byte[size];
        FillRecord(twin, program, device, _customData, Matrix4x4.Identity, Color.White, textures, skinned: false, instanced: false);
        _customRecord = ArenaFor(twin.DrawInterface).Write(_cmd!, device, _device!.Frame, _customData);
        if (twin.Kind == V2ProgramKind.Lit) ViewConstants(twin, program, _v2);
    }

    /// <summary>
    /// One indexed custom v2 draw with the current record (<see cref="CustomRecordV2"/>): push words 0–1 name the record,
    /// words 2–3 carry <paramref name="word2"/> and <paramref name="word3"/> (a terrain chunk's corner). Count the draws with
    /// <see cref="CountDraws"/>.
    /// </summary>
    public void DrawCustomV2(int indexCount, int firstIndex, uint word2, uint word3)
    {
        PushCustom(word2, word3);
        _cmd!.DrawIndexed(indexCount, 1, firstIndex);
        V2Draws++;
    }

    /// <summary>One non-indexed custom v2 draw of <paramref name="vertexCount"/> vertices with the current record (the sky's quad).</summary>
    public void DrawCustomV2(int vertexCount)
    {
        PushCustom(0, 0);
        _cmd!.Draw(vertexCount);
        V2Draws++;
    }

    private void PushCustom(uint word2, uint word3)
    {
        if (!_customRecord.IsValid) throw new InvalidOperationException("No custom v2 record is written (CustomRecordV2).");
        var push = MemoryMarshal.Cast<byte, uint>(_customPush.AsSpan());
        push[LitInterface2.DrawBufferWord] = _customRecord.Buffer.Value;
        push[LitInterface2.DrawIndexWord] = _customRecord.Index;
        push[LitInterface2.TerrainChunkWord] = word2;
        push[LitInterface2.TerrainChunkWord + 1] = word3;
        _v2!.PushConstants(_customPush);
    }

    /// <summary><see cref="DrawInstanced"/> with the program's v2 twin: one draw record for the batch, the instances in their stream.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private int DrawInstancedV2(V2Twin twin, MeshGpu mesh, GpuProgram program, Color albedo, ReadOnlySpan<TextureBinding> textures, bool twoSided,
        ReadOnlySpan<InstanceData> instances, int maxPerDraw, bool skinned)
    {
        if (!skinned)
        {
            // M23 A7: instances of a static mesh with meshlets: one task workgroup row per instance, the instances in storage.
            var desc = Pipeline(program.Handle, mesh.LayoutFor(true, false), twoSided);
            if (UsesMeshlets(twin, mesh, desc, albedo, out var meshlets))
            {
                var cmd0 = _cmd!;
                var slice = cmd0.Transient(instances.Length * InstanceStride, BufferUsage.Storage, out var bytes);
                MemoryMarshal.AsBytes(instances).CopyTo(bytes);
                var perDraw = Math.Clamp(maxPerDraw, 1, MaxMeshletInstancesPerDraw);
                var meshletCalls = 0;
                for (var first = 0; first < instances.Length; first += perDraw)
                {
                    var count = Math.Min(perDraw, instances.Length - first);
                    var offset = slice with { Offset = slice.Offset + first * InstanceStride, Size = count * InstanceStride };
                    DrawMeshletsV2(twin, program, meshlets, desc, Matrix4x4.Identity, albedo, textures, offset, count);
                    meshletCalls++;
                }
                DeviceDraws += meshletCalls;
                return meshletCalls;
            }
        }
        var cmd = BeginV2Draw(twin, program, mesh, Pipeline(program.Handle, mesh.LayoutFor(true, skinned), twoSided), Matrix4x4.Identity, albedo, textures,
            skinned, instanced: true, out var streams);
        var instanceSlice = cmd.Transient(instances.Length * InstanceStride, BufferUsage.Vertex, out var data);
        MemoryMarshal.AsBytes(instances).CopyTo(data);
        _slices[0] = instanceSlice;
        cmd.BindVertexBuffers(streams, _slices.AsSpan(0, 1));
        var max = Math.Max(1, maxPerDraw);
        var calls = 0;
        for (var first = 0; first < instances.Length; first += max)
        {
            var count = Math.Min(max, instances.Length - first);
            if (mesh.IndexCount > 0) cmd.DrawIndexed(mesh.IndexCount, count, firstInstance: first);
            else cmd.Draw(mesh.VertexCount, count, firstInstance: first);
            calls++;
        }
        DeviceDraws += calls;
        return calls;
    }

    // ---------------------------------------------------------------- meshlets (M23 A7)

    /// <summary>The most instances one meshlet draw takes (the task workgroups' y dimension, at most 65,535 on every GPU).</summary>
    public const int MaxMeshletInstancesPerDraw = 65535;

    private readonly byte[] _meshletPush = new byte[MeshletPushBytes];

    /// <summary>The bytes of push constants a meshlet draw sets (words 0–7; yeti_meshlet.glsl).</summary>
    internal const int MeshletPushBytes = 32;

    /// <summary>The meshlet flags (yeti_meshlet.glsl).</summary>
    internal const uint MeshletFrustum = 1, MeshletCone = 2, MeshletInstanced = 4;

    /// <summary>The meshlet settings the draws follow (the client plugin's resource); null: no meshlets.</summary>
    public MeshletRendering? Meshlets { get; set; }

    /// <summary>The frame's counters (meshlet draws and, with <see cref="MeshletRendering.CpuStatistics"/>, culled meshlets).</summary>
    public RenderStats? Stats { get; set; }

    /// <summary>Meshlet draws made (tests).</summary>
    public int MeshletDraws { get; private set; }

    /// <summary>
    /// Whether this draw takes the meshlet path: the twin has a mesh-shader variant, the mesh a meshlet buffer, meshlets are
    /// on, and the draw is order-independent (an opaque colour and opaque vertex colours: the meshlets of one draw
    /// rasterize in any order).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool UsesMeshlets(V2Twin twin, MeshGpu mesh, in PipelineDesc pipeline, Color albedo, out MeshletGpu meshlets)
    {
        meshlets = mesh.Meshlets!;
        return twin.Meshlet != null && meshlets != null && meshlets.OpaqueColors && albedo.A == 255 && pipeline.Primitive == Primitive.Triangles
            && Meshlets is { Enabled: true };
    }

    /// <summary>
    /// One meshlet draw (M23 A7): the draw record as the classic v2 path writes it, the mesh-shader pipeline, and push words
    /// 2–7 naming the meshlet buffer, the culling and (with <paramref name="instanceCount"/> above 0) the instances in
    /// <paramref name="instances"/>; then one task workgroup per 32 meshlets per instance.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private void DrawMeshletsV2(V2Twin twin, GpuProgram program, MeshletGpu meshlets, in PipelineDesc v1, in Matrix4x4 transform, Color albedo,
        ReadOnlySpan<TextureBinding> textures, BufferSlice instances, int instanceCount)
    {
        if (!Active) throw new InvalidOperationException("MeshDraw needs a camera on the device (MeshDraw.Active).");
        OpenSection();
        var cmd = _cmd!;
        var list = _v2!;
        var device = list.Device2;
        if (_v2CameraDirty) PrepareCameraV2();
        if (!_v2Declared)
        {
            list.UseHeap(_heapUses.AsSpan(0, _heapUseCount));
            _v2Declared = true;
        }
        var instanced = instanceCount > 0;
        cmd.BindPipeline(list.Device2.GetPipeline2(v1 with
        {
            Shader = twin.Meshlet!.Value,
            Layout = VertexLayout.Empty,
            FrontCcw = !v1.FrontCcw,
            Depth = v1.Depth with { Compare = GpuConventions2.Full.DepthCompare(v1.Depth.Compare) },
        }));
        var data = _record.AsSpan();
        FillRecord(twin, program, device, data, transform, albedo, textures, skinned: false, instanced);
        var draw = _drawArena.Write(cmd, device, _device!.Frame, data);
        if (twin.Kind == V2ProgramKind.Lit) ViewConstants(twin, program, list);

        var settings = Meshlets!;
        var flags = settings.FrustumCulling ? MeshletFrustum : 0u;
        // The cones assume a perspective eye and culled back faces (the view's culling: v1's flipped passes cull the front).
        var perspective = _view.Projection.M44 == 0;
        if (settings.ConeCulling && perspective && v1.Cull == _view.Cull && v1.Cull != CullMode.None) flags |= MeshletCone;
        if (instanced) flags |= MeshletInstanced;
        var push = MemoryMarshal.Cast<byte, uint>(_meshletPush.AsSpan());
        push[LitInterface2.DrawBufferWord] = draw.Buffer.Value;
        push[LitInterface2.DrawIndexWord] = draw.Index;
        push[2] = device.HeapIndexOf(meshlets.Buffer).Value;
        push[3] = (uint)meshlets.Count;
        push[4] = flags;
        push[5] = instanced ? device.HeapIndexOf(instances.Buffer).Value : 0;
        push[6] = instanced ? (uint)(instances.Offset / 4) : 0;
        push[7] = 0;
        list.PushConstants(_meshletPush);
        var rows = Math.Max(1, instanceCount);
        list.DrawMeshTasks((meshlets.Count + 31) / 32, rows);
        V2Draws++;
        MeshletDraws++;
        if (Stats is { } stats)
        {
            stats.MeshletDraws++;
            stats.MeshletsSubmitted += (long)meshlets.Count * rows;
            if (settings.CpuStatistics && meshlets.Cpu != null && !instanced) CountCulled(stats, meshlets.Cpu, transform, flags);
        }
    }

    /// <summary>The CPU reference of the task stage's culling for one draw (<see cref="MeshletRendering.CpuStatistics"/>).</summary>
    private void CountCulled(RenderStats stats, MeshletData data, in Matrix4x4 transform, uint flags)
    {
        var (model, mvp, _) = RaylibMath.MeshMatrices(transform, _view.View, _view.Projection, false);
        var camera = MeshletCulling.CameraInObject(_view.View, model);
        var cones = (flags & MeshletCone) != 0 && MeshletCulling.KeepsWinding(model);
        foreach (ref readonly var m in data.Meshlets.AsSpan())
        {
            switch (MeshletCulling.Classify(m, mvp, camera, (flags & MeshletFrustum) != 0, cones))
            {
                case MeshletCull.Frustum: stats.MeshletsFrustumCulled++; break;
                case MeshletCull.Cone: stats.MeshletsConeCulled++; break;
            }
        }
    }

    /// <summary>
    /// Sets a lit twin's view constants on the open pass unless it has them (each pass starts with zeros): the view's
    /// lighting, copied from the v1 block when the view's uniforms changed (<see cref="GpuProgram.ViewVersion"/>).
    /// </summary>
    private void ViewConstants(V2Twin twin, GpuProgram program, ICommandListV2 list)
    {
        if (twin.ViewVersion != program.ViewVersion)
        {
            var layout = twin.ViewLayout!;
            if (twin.ViewBytes.Length != layout.Size) twin.ViewBytes = new byte[layout.Size];
            else Array.Clear(twin.ViewBytes);
            twin.View!.Copy(program.Block, twin.ViewBytes);
            twin.ViewVersion = program.ViewVersion;
        }
        if (ReferenceEquals(_passView, twin) && _passViewVersion == twin.ViewVersion) return;
        list.SetViewConstants(twin.ViewBytes);
        _passView = twin;
        _passViewVersion = twin.ViewVersion;
    }

    private static void Matrix(Span<byte> data, int offset, in Matrix4x4 raylib)
    {
        // GLSL's m[c][r] is the raylib-order matrix's M(r+1)(c+1), as the v1 uniform writer stores it.
        var t = Matrix4x4.Transpose(raylib);
        MemoryMarshal.Write(data[offset..], in t);
    }

    /// <summary>An <c>ivec4</c>.</summary>
    private readonly record struct Int4(int X, int Y, int Z, int W);
}
