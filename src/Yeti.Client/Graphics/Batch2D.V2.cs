using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// M23 A6d: batch draws on v2 programs on the full tier. A screen or 2D program with a batch twin
/// (<see cref="BatchInterface2"/>) flushed through a command list that draws v2 programs writes one draw record per draw
/// call (the program's whole v1 block: the batch's matrices and the caller's staged values; the draw's texture and the
/// engine textures as heap indices at their v1 units) in a per-frame arena of its family, and draws with two words of push
/// constants naming it: no uniform pushes, texture units or per-draw descriptor writes. The textures are declared to the
/// graph, which orders them after the passes that wrote them (a post pass reads the scene, the bloom chain, the AO).
/// </summary>
internal sealed partial class Batch2D
{
    private readonly List<(V2DrawInterface Family, RecordArena Arena)> _v2Arenas = [];
    private readonly GpuPipeline[] _pipelines2 = new GpuPipeline[3];
    private readonly int[] _v2Textures = new int[LitInterface2.Units], _v2Samplers = new int[LitInterface2.Units];
    private readonly HeapUse[] _v2Uses = new HeapUse[MaxEngineTextures + 1];
    private readonly byte[] _v2Push = new byte[LitInterface2.PushBytes];
    private byte[] _v2Record = [];

    /// <summary>The default shader on the current device (tests), or null before the first section.</summary>
    internal GpuProgram? DefaultProgram => _default;

    /// <summary>Draw calls made with v2 programs (tests, stats).</summary>
    public int V2DrawCalls { get; private set; }

    /// <summary>
    /// Compiles the default shader's v2 twin on <paramref name="device"/> at the full tier (sprites, text, UI and shapes then
    /// draw through it); nothing on other tiers or with <see cref="BatchInterface2.NoV2Batch2DVariable"/>. A twin that fails
    /// to compile leaves the default shader on v1.
    /// </summary>
    private static void AttachDefaultTwin(IGpuDevice device, GpuProgram program)
    {
        if (device is not IGpuDevice2 { Caps2.IsFull: true } device2 || LitInterface2.V2Off(BatchInterface2.NoV2Batch2DVariable)) return;
        var family = DefaultFamily;
        var result = device2.CreateShader2(new ShaderDesc2(DefaultVertex2, DefaultFragment2, DefaultProgramName + " (v2)", LitInterface2.Defines("", false),
            family.Include));
        if (result.Ok) program.V2 = new V2Twin(result.Shader, V2ProgramKind.Plain, false, program, "", family);
    }

    /// <summary>The program's batch twin and the list to draw it through, when this flush takes the v2 path.</summary>
    private static bool UsesV2(GpuProgram program, ICommandList cmd, out V2Twin twin, out ICommandListV2 list)
    {
        twin = program.V2!;
        list = (cmd as ICommandListV2)!;
        return twin is { DrawInterface.MeshPrefix: false } && list is { DrawsV2: true };
    }

    /// <summary>The record arena of a batch family.</summary>
    private RecordArena ArenaFor(V2DrawInterface family)
    {
        foreach (var (f, arena) in _v2Arenas)
            if (ReferenceEquals(f, family)) return arena;
        var created = new RecordArena(family.Layout.Size, BatchInterface2.RecordsPerSlice);
        _v2Arenas.Add((family, created));
        return created;
    }

    /// <summary>
    /// The flush's draw calls with <paramref name="program"/>'s twin (after <see cref="Submit"/> bound the vertices and
    /// indices): the pipelines as the v1 ones with the twin, raylib's winding as the device's v2 front face sees it, and the
    /// full tier's depth compare; then per draw call its record, push constants and draw.
    /// </summary>
    private void SubmitV2(IGpuDevice device, ICommandList cmd, ICommandListV2 list, GpuProgram program, V2Twin twin)
    {
        var device2 = list.Device2;
        _ = WriteMatrices(program); // into the block, where the records copy them from
        var formats = Formats(device, _target.Pass, out var samples);
        var depth = _target.Depth with { Compare = GpuConventions2.Full.DepthCompare(_target.Depth.Compare) };
        for (var slot = 0; slot < 3; slot++)
        {
            var primitive = slot == 0 ? Primitive.Lines : Primitive.Triangles;
            _pipelines2[slot] = device2.GetPipeline2(new PipelineDesc(twin.Shader, Layout, primitive, _blend, depth, _target.Cull, FrontCcw: false,
                ColorMask.All, formats, samples));
        }

        // Units the flush doesn't bind read the white texture (the screen passes gate every optional texture with a flag),
        // then the engine textures (constant over the flush).
        var white = device2.V1.White;
        Array.Fill(_v2Textures, (int)device2.HeapIndexOf(white).Value);
        Array.Fill(_v2Samplers, (int)device2.SamplerHeapIndexOf(white).Value);
        var uses = 0;
        for (var i = 0; i < _extraCount; i++)
        {
            var (unit, texture, sampler) = _extra[i];
            if ((uint)unit >= LitInterface2.Units || texture.IsNull) continue;
            _v2Textures[unit] = (int)device2.HeapIndexOf(texture).Value;
            _v2Samplers[unit] = (int)(sampler.IsNull ? device2.SamplerHeapIndexOf(texture) : device2.HeapIndexOf(sampler)).Value;
            _v2Uses[uses++] = HeapUse.Sampled(texture);
        }

        var family = twin.DrawInterface;
        var layout = family.Layout;
        if (_v2Record.Length != layout.Size) _v2Record = new byte[layout.Size];
        var offTextures = layout.OffsetOf("yetiTextures");
        var offSamplers = layout.OffsetOf("yetiSamplers");
        var flip = _target.Pass.IsSwapchain
            ? new Vector4(-1f, _target.Viewport.Y + _target.Viewport.Height, 0f, 0f) // yetiFragCoord counts the window's rows from its bottom
            : new Vector4(1f, 0f, 0f, 0f);
        var arena = ArenaFor(family);
        var bound = default(GpuPipeline);
        var declared = default(GpuTexture);
        for (int i = 0, vertexOffset = 0; i < _drawCounter; i++)
        {
            ref readonly var d = ref _draws[i];
            if (d.VertexCount > 0)
            {
                var texture = d.Texture.IsNull ? DefaultTexture : d.Texture;
                if (texture != declared || uses > 0)
                {
                    _v2Uses[uses++] = HeapUse.Sampled(texture);
                    list.UseHeap(_v2Uses.AsSpan(0, uses));
                    uses = 0;
                    declared = texture;
                }
                var lineQuads = d.Mode == Lines && ReferenceEquals(program, _default); // lines as triangles (M20)
                var vertices = 0;
                if (lineQuads)
                {
                    vertices = LineQuadsV2(cmd, vertexOffset, d.VertexCount);
                    _ = WriteMatrices(program, RlMatrix.Identity); // the quads are in NDC
                }
                var record = _v2Record.AsSpan();
                record.Clear();
                twin.Draw.Copy(program.Block, record);
                MemoryMarshal.Write(record[layout.OffsetOf("yetiFragCoordFlip")..], in flip);
                // The draw's texture on unit 0, the engine textures on theirs; each sampler slot takes its v1 unit's.
                _v2Textures[TextureUnits.Albedo] = (int)device2.HeapIndexOf(texture).Value;
                _v2Samplers[TextureUnits.Albedo] = (int)device2.SamplerHeapIndexOf(texture).Value;
                var slots = MemoryMarshal.Cast<byte, int>(record.Slice(offTextures, LitInterface2.Units * 4));
                var slotSamplers = MemoryMarshal.Cast<byte, int>(record.Slice(offSamplers, LitInterface2.Units * 4));
                var slotUnits = twin.SamplerUnits!;
                for (var k = 0; k < slotUnits.Length; k++)
                {
                    var unit = (uint)slotUnits[k] < LitInterface2.Units ? slotUnits[k] : LitInterface2.Units - 1;
                    slots[k] = _v2Textures[unit];
                    slotSamplers[k] = _v2Samplers[unit];
                }
                var r = arena.Write(cmd, device2, device.Frame, record);
                var push = MemoryMarshal.Cast<byte, uint>(_v2Push.AsSpan());
                push[LitInterface2.DrawBufferWord] = r.Buffer.Value;
                push[LitInterface2.DrawIndexWord] = r.Index;
                list.PushConstants(_v2Push);

                var pipeline = _pipelines2[d.Mode == Lines && !lineQuads ? 0 : d.Mode == Triangles || lineQuads ? 1 : 2];
                if (pipeline != bound)
                {
                    cmd.BindPipeline(pipeline);
                    bound = pipeline;
                }
                if (lineQuads)
                {
                    cmd.Draw(vertices, 1, 0);
                    cmd.BindVertexBuffers(0, _vertexSlice);
                    _ = WriteMatrices(program);
                }
                else if (d.Mode is Lines or Triangles) cmd.Draw(d.VertexCount, 1, vertexOffset);
                else cmd.DrawIndexed(d.VertexCount / 4 * 6, 1, vertexOffset / 4 * 6);
                DrawCalls++;
                V2DrawCalls++;
            }
            vertexOffset += d.VertexCount + d.VertexAlignment;
        }
    }

    /// <summary><see cref="DrawLineQuads"/>'s expansion for a v2 draw: binds the quads' vertices and returns their count.</summary>
    private int LineQuadsV2(ICommandList cmd, int first, int count)
    {
        var needed = count / 2 * LineQuads.VerticesPerSegment;
        if (_lineQuads.Length < needed) Array.Resize(ref _lineQuads, Math.Max(needed, _lineQuads.Length * 2));
        var mvp = RlMath.Multiply(_modelview, _projection);
        var vertices = LineQuads.Expand(_vertices.AsSpan(first, count), mvp, _target.Viewport.Width, _target.Viewport.Height, _target.Cull, _lineQuads);
        _lineSlice[0] = cmd.Transient(Math.Max(vertices, 1) * Vertex2D.Size, BufferUsage.Vertex, out var data);
        MemoryMarshal.AsBytes(_lineQuads.AsSpan(0, vertices)).CopyTo(data);
        cmd.BindVertexBuffers(0, _lineSlice);
        return vertices;
    }
}
