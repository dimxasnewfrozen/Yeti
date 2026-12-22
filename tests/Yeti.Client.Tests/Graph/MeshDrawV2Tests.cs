using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23 A6c (D-077 A6 answer 2): per-draw storage and the mesh draws on v2 programs. The records' std430 layouts and their
/// generated GLSL, the copy of a v1 block into a record, the per-frame arena carved from the frame ring, the frame
/// recorder's v2 commands, and <see cref="MeshDraw"/>'s v2 path on a recording full-tier device: push constants naming
/// the records, heap indices instead of texture units, no uniform pushes or texture bindings, and the camera's resources
/// other passes wrote declared to the graph.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class MeshDrawV2Tests
{
    private const string Vertex = """
        #version 330
        in vec3 vertexPosition;
        in vec3 vertexNormal;
        in mat4 instanceTransform;
        in vec4 instanceColor;
        uniform mat4 mvp;
        uniform mat4 matModel;
        uniform mat4 matNormal;
        uniform mat4 matView;
        uniform mat4 matProjection;
        uniform int instancing;
        uniform int yetiBoneOffset;
        void main() { gl_Position = mvp * vec4(vertexPosition, 1.0); }
        """;

    private const string Fragment = """
        #version 330
        uniform sampler2D texture0;
        uniform vec4 colDiffuse;
        uniform float alphaCutoff;
        uniform float emissive;
        uniform vec4 yetiPbr;
        uniform vec3 viewPos;
        uniform vec3 dirColor[4];
        uniform float pointRange[8];
        uniform int dirCount;
        out vec4 finalColor;
        void main() { finalColor = colDiffuse; }
        """;

    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    private static readonly RectI Target = new(0, 0, 640, 480);

    // ------------------------------------------------------------------ layouts

    [Fact]
    public void The_draw_record_has_std430_offsets_and_a_size_that_is_a_multiple_of_16()
    {
        var d = LitInterface2.DrawLayout;
        Assert.Equal(0, d.OffsetOf("mvp"));
        Assert.Equal(256, d.OffsetOf("matProjection"));
        Assert.Equal(320, d.OffsetOf("colDiffuse"));
        Assert.Equal(384, d.OffsetOf("yetiMotion"));
        Assert.Equal(400, d.OffsetOf("emissive"));
        Assert.Equal(428, d.OffsetOf("instancing"));
        Assert.Equal(440, d.OffsetOf("yetiCoverage")); // M24 A1: after the fog image's int
        Assert.Equal(448, d.OffsetOf("yetiTranslucency")); // M24 A1: a vec4, aligned to 16
        Assert.Equal(464, d.OffsetOf("yetiWind")); // M24 A3: the world wind and the draw's response, four vec4s
        Assert.Equal(512, d.OffsetOf("yetiWindResponse"));
        Assert.Equal(528, d.OffsetOf("yetiTextures")); // int[16]: stride 4 under std430 (16 under std140)
        Assert.Equal(-1, d.IndexOf("yetiSamplers")); // M23b B0a: combined heap slots carry the sampler
        Assert.Equal(592, d.OffsetOf("yetiBuffers"));
        Assert.Equal(608, d.Size);
        Assert.Equal(4, d.Strides[d.IndexOf("yetiTextures")]);
    }

    [Fact]
    public void Std430_packs_scalars_after_vec3_strides_vec3_arrays_by_16_and_keeps_macro_sized_arrays_as_arrays()
    {
        var layout = new Std430Layout("T",
        [
            new("a", UniformType.Vec3),
            new("b", UniformType.Float), // packs into the vec3's last word
            new("c", UniformType.Vec3, 2),
            new("d", UniformType.Float),
            new("e", UniformType.Vec3, 1, "MAX_E"), // an array of one: 16 bytes, not 12
            new("f", UniformType.Float, 3),
            new("g", UniformType.Vec2),
            new("h", UniformType.Mat4),
        ]);
        Assert.Equal([0, 12, 16, 48, 64, 80, 96, 112], layout.Offsets);
        Assert.Equal(16, layout.Strides[2]);
        Assert.Equal(4, layout.Strides[5]);
        Assert.Equal(176, layout.Size);
        Assert.Contains("vec3 e[MAX_E];", layout.Declaration(), StringComparison.Ordinal);
        // std140 (a uniform block): every array element takes a multiple of 16.
        var block = new Std430Layout("B", [new("f", UniformType.Float, 3), new("v", UniformType.Vec2), new("g", UniformType.Vec2, 2)], std140: true);
        Assert.Equal([0, 48, 64], block.Offsets);
        Assert.Equal(96, block.Size);
        Assert.StartsWith("layout(set = 1, binding = 0, std140) uniform B\n{\n    float f[3];", block.BlockDeclaration(1, 0, "b"), StringComparison.Ordinal);
        Assert.Contains("float f[3];", layout.Declaration(), StringComparison.Ordinal);
    }

    /// <summary>
    /// M23a review: a family of scalars and vec2s aligns to 8 (or 4) under std430, so GLSL's <c>records[]</c> stride could be 24
    /// where the arena's is 32; the declaration pads to the arena's stride. A family with a 16-aligned member needs none.
    /// </summary>
    [Fact]
    public void A_record_without_a_16_aligned_member_is_padded_to_its_16_byte_stride()
    {
        // 20 bytes of members: std430 alone would stride Align(20, 8) = 24; the arena strides 32.
        var vec2s = new Std430Layout("S", [new("a", UniformType.Float), new("b", UniformType.Vec2), new("c", UniformType.Float)]);
        Assert.Equal([0, 8, 16], vec2s.Offsets);
        Assert.Equal(8, vec2s.Alignment);
        Assert.Equal(32, vec2s.Size);
        Assert.Equal(3, vec2s.PaddingWords);
        Assert.EndsWith("    float c;\n    uint yetiPad[3];\n};\n", vec2s.Declaration(), StringComparison.Ordinal);

        // Scalars only: 12 bytes, aligned to 4, padded to 16.
        var scalars = new Std430Layout("F", [new("x", UniformType.Float), new("y", UniformType.Int), new("z", UniformType.Float)]);
        Assert.Equal((4, 16, 1), (scalars.Alignment, scalars.Size, scalars.PaddingWords));

        // Already a multiple of the stride (a float[4] of 16 bytes, or 28 bytes aligned to 8 → 32): no padding.
        Assert.Equal(0, new Std430Layout("A", [new("w", UniformType.Float, 4)]).PaddingWords);
        Assert.Equal(0, new Std430Layout("B", [new("a", UniformType.Float), new("b", UniformType.Vec2), new("c", UniformType.Int, 3)]).PaddingWords);
        // A 16-aligned member, or a std140 block: none either.
        Assert.Equal(0, new Std430Layout("C", [new("v", UniformType.Vec3), new("s", UniformType.Float), new("t", UniformType.Float)]).PaddingWords);
        Assert.Equal(0, new Std430Layout("D", [new("s", UniformType.Float)], std140: true).PaddingWords);
        Assert.DoesNotContain("yetiPad", new Std430Layout("D", [new("s", UniformType.Float)], std140: true).BlockDeclaration(1, 0, "d"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_view_record_is_sized_by_the_light_limits_the_defines_set()
    {
        var defaults = LitInterface2.ViewLayout("");
        var small = LitInterface2.ViewLayout("#define MAX_POINT 2\n#define MAX_SPOT 1\n");
        Assert.Equal(8, defaults.Members[defaults.IndexOf("pointRange")].Count);
        Assert.Equal(2, small.Members[small.IndexOf("pointRange")].Count);
        Assert.Equal(1, small.Members[small.IndexOf("spotCone")].Count);
        Assert.True(small.Size < defaults.Size);
        // The generated GLSL sizes the arrays by the same macros, so it matches any limits.
        Assert.Contains("float pointRange[MAX_POINT];", LitInterface2.LitGlsl, StringComparison.Ordinal);
        Assert.Contains("#define viewPos (yetiLitView.viewPos)", LitInterface2.LitGlsl, StringComparison.Ordinal);
        Assert.Contains("layout(set = 1, binding = 0, std140) uniform YetiLitViewBlock", LitInterface2.LitGlsl, StringComparison.Ordinal);
        // The view constants are a uniform block (std140): float arrays have a 16-byte stride there.
        Assert.Equal(16, defaults.Strides[defaults.IndexOf("pointRange")]);
        Assert.Contains("#define mvp (yetiDraw.mvp)", LitInterface2.DrawGlsl, StringComparison.Ordinal);
        Assert.Contains("#define shadowMap yetiDrawTexture(14)", LitInterface2.DrawGlsl, StringComparison.Ordinal);
    }

    [Fact]
    public void The_atlas_layout_stays_v1s_so_yetiNdcToUv_does_not_flip_for_v1_readers()
    {
        // D-077 A6b decision 2 flips yetiNdcToUv under YETI_V2_TARGET when an atlas's writer changes the atlas's layout. The
        // v2 shadow writer keeps it (the light's projection, an upright viewport onto the rows v1's flipped one gives), and
        // yetiNdcToUv also maps camera images (SSAO, SSR), so the helper stays as it is on every target.
        var native = ShaderPreprocessor.PlatformSource(GpuConventions.Native);
        Assert.Contains("#define YETI_V2_TARGET 1", native, StringComparison.Ordinal);
        Assert.Contains("return ndc * 0.5 + 0.5;", native, StringComparison.Ordinal);
        Assert.Contains("vec2 yetiNdcToUv(vec2 ndc) { return ndc * 0.5 + 0.5; }", ShaderInterface2.Prelude(ShaderTarget2.Full, compute: false), StringComparison.Ordinal);
        Assert.DoesNotContain("yetiNdcToUv", LitInterface2.Platform, StringComparison.Ordinal);
        Assert.Contains("#define YETI_V2_TARGET 1", LitInterface2.Platform, StringComparison.Ordinal);
    }

    [Fact]
    public void V1_compiles_get_the_engine_shaders_with_their_v2_branches_resolved_away()
    {
        const string source = "a\n#ifndef YETI_V2 // v1 only\nb\n#else\nB\n#endif\n#ifdef YETI_V2\nc\n#if X\nd\n#endif\n#else\ne\n#endif\n#if Y\nf\n#endif\n";
        Assert.Equal("a\nb\ne\n#if Y\nf\n#endif\n", ShaderPreprocessor.StripV2(source));
        Assert.Throws<InvalidDataException>(() => ShaderPreprocessor.StripV2("#ifdef YETI_V2\nx\n"));
        Assert.Throws<InvalidDataException>(() => ShaderPreprocessor.StripV2("#ifdef YETI_V2\nx\n#elif Z\n#endif\n"));
        foreach (var file in new[] { "lit.vert", "lit.frag", "shadow_cutout.frag", "yeti_vertex.glsl", "yeti_lighting.glsl", "yeti_clusters.glsl", "yeti_fog.glsl" })
        {
            Assert.DoesNotContain("YETI_V2", LitShader.ReadResource(file), StringComparison.Ordinal);
            Assert.Contains("YETI_V2", LitShader.ReadResourceRaw(file), StringComparison.Ordinal);
        }
    }

    // ------------------------------------------------------------------ the block copy

    [Fact]
    public void A_v1_blocks_values_land_at_the_records_std430_offsets()
    {
        var device = new RecordingDevice { Caps = Sdl3Like };
        var program = GpuProgram.Compile(device, Vertex, Fragment, "", "lit", out var log) ?? throw new InvalidOperationException(log);
        var w = program.Begin();
        w.Set(program.Find("viewPos"), new Vector3(1, 2, 3));
        w.SetArray(program.Find("dirColor"), [new Vector3(4, 5, 6), new Vector3(7, 8, 9)]);
        w.SetArray(program.Find("pointRange"), [10f, 11f, 12f]);
        w.Set(program.Find("dirCount"), 2);
        program.Push(w);

        var layout = new Std430Layout("View", [.. LitInterface2.ViewLayout("").Members]); // std430: the copy converts strides
        var copy = new BlockTranscoder(layout, program.Reflection, LitInterface2.AllMembers(layout));
        var record = new byte[layout.Size];
        copy.Copy(program.Block, record);

        Assert.Equal(4, copy.Count); // the members both have; the rest stay zero
        Assert.Equal(new Vector3(1, 2, 3), MemoryMarshal.Read<Vector3>(record.AsSpan(layout.OffsetOf("viewPos"))));
        var dir = layout.OffsetOf("dirColor");
        Assert.Equal(new Vector3(7, 8, 9), MemoryMarshal.Read<Vector3>(record.AsSpan(dir + 16)));
        var range = layout.OffsetOf("pointRange");
        Assert.Equal(12f, MemoryMarshal.Read<float>(record.AsSpan(range + 8))); // std430: 4-byte stride
        Assert.Equal(2, MemoryMarshal.Read<int>(record.AsSpan(layout.OffsetOf("dirCount"))));
        Assert.Equal(0f, MemoryMarshal.Read<float>(record.AsSpan(layout.OffsetOf("fogStart"))));

        // Into the real view constants (std140): the same values at a uniform block's strides.
        var view = LitInterface2.ViewLayout("");
        var constants = new byte[view.Size];
        new BlockTranscoder(view, program.Reflection, LitInterface2.AllMembers(view)).Copy(program.Block, constants);
        Assert.Equal(12f, MemoryMarshal.Read<float>(constants.AsSpan(view.OffsetOf("pointRange") + 32)));
        Assert.Equal(new Vector3(7, 8, 9), MemoryMarshal.Read<Vector3>(constants.AsSpan(view.OffsetOf("dirColor") + 16)));
    }

    // ------------------------------------------------------------------ the arena

    [Theory]
    [InlineData(0, 0)]
    [InlineData(16, 240)]
    [InlineData(256, 0)]
    [InlineData(1200, 80)]
    public void A_slice_starts_its_records_on_the_uniform_alignment(int offset, int skip) => Assert.Equal(skip, RecordArena.Skip(offset));

    [Fact]
    public void The_arena_hands_out_aligned_records_in_ring_slices_and_starts_over_each_frame()
    {
        var device = new RecordingDevice { Caps = Sdl3Like };
        var v2 = new RecordingDevice2(device);
        var arena = new RecordArena(64, recordsPerSlice: 3);
        Assert.Equal(RecordArena.UniformAlignment, arena.Stride); // M23b B0a: every record at a uniform buffer offset
        var cmd = device.BeginFrame(64, 64)!;
        var refs = new List<RecordRef>();
        for (var i = 0; i < 5; i++)
        {
            refs.Add(arena.Allocate(cmd, v2, device.Frame, out var data));
            data[0] = (byte)(i + 1);
        }
        // Write: a record built in CPU memory, copied into the ring in one go (the hot path's).
        refs.Add(arena.Write(cmd, v2, device.Frame, Enumerable.Repeat((byte)6, 64).ToArray()));
        Assert.Throws<ArgumentException>(() => arena.Write(cmd, v2, device.Frame, new byte[16]));
        Assert.Equal(2, arena.Slices);
        Assert.Equal(refs[0].Slice.Offset + arena.Stride, refs[1].Slice.Offset);
        Assert.Equal(refs[1].Slice.Offset + arena.Stride, refs[2].Slice.Offset);
        // Each record is where its slice says, aligned, one record long.
        foreach (var (r, i) in refs.Select((r, i) => (r, i)))
        {
            Assert.Equal(0, r.Slice.Offset % RecordArena.UniformAlignment);
            Assert.Equal(64, r.Slice.Size);
            var chunk = device.RingBuffers.Select((b, k) => (b, k)).First(x => x.b == r.Slice.Buffer).k;
            Assert.Equal((byte)(i + 1), device.Ring.Chunk(chunk)[r.Slice.Offset]);
        }
        device.EndFrame(cmd);
        cmd = device.BeginFrame(64, 64)!;
        arena.Allocate(cmd, v2, device.Frame, out _);
        Assert.Equal(1, arena.Count);
        Assert.Equal(1, arena.Slices);
        device.EndFrame(cmd);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecordArena(40));
    }

    [Fact]
    public void A_record_pushes_its_address_as_two_words()
    {
        var words = new uint[2];
        new RecordRef(default, 0x1234_5678_9ABC_DEF0UL).Push(words);
        Assert.Equal([0x9ABC_DEF0u, 0x1234_5678u], words);
    }

    // ------------------------------------------------------------------ the frame recorder

    [Fact]
    public void The_recorder_replays_v2_commands_and_declares_the_heap_resources_earlier_passes_wrote()
    {
        var device = new RecordingDevice { Caps = Sdl3Like };
        var v2 = new RecordingDevice2(device);
        var recorder = new FrameRecorder(v2);
        var atlas = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "atlas"));
        var volume = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba16F, TextureUsage.Storage, Name: "volume", Depth: 2));
        var scene = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        var white = device.White;
        var frame = device.BeginFrame(64, 64)!;
        recorder.Begin(frame);
        Assert.True(recorder.DrawsV2);
        recorder.BeginRenderPass(new RenderPassDesc(0, default, new DepthAttachment(atlas, LoadOp.Clear), Name: "atlas"));
        recorder.EndRenderPass();
        recorder.BeginComputePass([StorageBinding.Of(0, volume)], "fog");
        recorder.EndComputePass();
        recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(scene, LoadOp.Clear), default, Name: "camera"));
        recorder.UseHeap([HeapUse.Sampled(atlas), HeapUse.Sampled(volume), HeapUse.Sampled(white)]);
        recorder.PushConstants([1, 0, 0, 0, 2, 0, 0, 0], 8);
        recorder.EndRenderPass();
        recorder.Execute();
        device.EndFrame(frame);

        Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));
        Assert.Equal(1, recorder.LastPushConstants);
        // The atlas is sampled, the storage-only volume read as storage (imageLoad, the general layout); white isn't dynamic.
        Assert.Contains("Render camera [v1]: ColorAttachment:scene, Sampled:atlas, StorageRead:volume", Enumerable.Range(0, recorder.Graph.PassCount)
            .Select(recorder.Graph.DescribePass));
        Assert.Contains("heap 3", v2.Log);
        Assert.Contains("push 8 8 0100000002000000", v2.Log);
    }

    [Fact]
    public void A_frame_drawn_straight_needs_a_list_that_draws_v2_and_the_portable_tier_has_none()
    {
        var device = new RecordingDevice { Caps = Sdl3Like };
        var target = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
        Assert.False(new FrameRecorder(new PortableGpuDevice(device)).DrawsV2);
        var recorder = new FrameRecorder(new RecordingDevice2(device)) { Direct = true };
        var frame = device.BeginFrame(8, 8)!;
        recorder.Begin(frame);
        recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target), default));
        recorder.PushConstants([0, 0, 0, 0]);
        recorder.EndRenderPass();
        // The recording device is a v1 device: v2 draws recorded for the full tier can't replay to it.
        Assert.Throws<InvalidOperationException>(recorder.Execute);
        device.EndFrame(frame);
    }

    // ------------------------------------------------------------------ MeshDraw's v2 path

    private sealed class Scene
    {
        public required RecordingDevice Device { get; init; }
        public required RecordingDevice2 V2 { get; init; }
        public required FrameRecorder Recorder { get; init; }
        public required GpuProgram Lit { get; init; }
        public required GpuProgram Depth { get; init; }
        public required MeshGpu Mesh { get; init; }
        public required GpuTexture Atlas { get; init; }
        public required GpuTexture Color { get; init; }
        public required GpuTexture DepthTarget { get; init; }
    }

    private static Scene Make()
    {
        var device = new RecordingDevice { Caps = Sdl3Like, Conventions = GpuConventions.Native };
        var v2 = new RecordingDevice2(device);
        var lit = GpuProgram.Compile(device, Vertex, Fragment, "", "lit", out var log) ?? throw new InvalidOperationException(log);
        var depth = GpuProgram.Compile(device, Vertex, Fragment, "", "shadow", out log) ?? throw new InvalidOperationException(log);
        lit.V2 = new V2Twin(v2.CreateShader2(new ShaderDesc2("", "", "lit (v2)")).Shader, V2ProgramKind.Lit, false, lit, "");
        depth.V2 = new V2Twin(v2.CreateShader2(new ShaderDesc2("", "", "shadow (v2)")).Shader, V2ProgramKind.Depth, false, depth, "");
        var mesh = new MeshGpu { VertexCount = 24, IndexCount = 36 };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex, Name: "positions"));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex, Name: "normals"));
        mesh.Indices = device.CreateBuffer(new BufferDesc(36 * 2, BufferUsage.Index, Name: "indices"));
        return new Scene
        {
            Device = device,
            V2 = v2,
            Recorder = new FrameRecorder(v2),
            Lit = lit,
            Depth = depth,
            Mesh = mesh,
            Atlas = device.CreateTexture(new TextureDesc(1024, 512, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "atlas")),
            Color = device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene")),
            DepthTarget = device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene depth")),
        };
    }

    private static readonly Matrix4x4 Transform = Matrix4x4.Transpose(Matrix4x4.CreateScale(2f, 1f, 0.5f) * Matrix4x4.CreateTranslation(1, 2, 3));

    private static ViewState CameraView(RecordingDevice device) => ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(3, 4, 9), Vector3.Zero, Vector3.UnitY),
        Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 500f), offscreen: true, device.Conventions, Target, null);

    /// <summary>
    /// The frame's v2 draws in order: each draw's record, read back from the ring through its uniform record binding (M23b
    /// B0a, before the frame ends), and the view constants the pass held at that draw (null: none set in the pass yet).
    /// </summary>
    private static List<(byte[] Draw, byte[]? View)> Records(Scene s)
    {
        var records = new List<(byte[], byte[]?)>();
        byte[]? view = null;
        foreach (var line in s.V2.Log)
        {
            if (line.StartsWith("render ", StringComparison.Ordinal)) view = null; // each pass starts without view constants
            else if (line.StartsWith("view ", StringComparison.Ordinal)) view = Convert.FromHexString(line["view ".Length..]);
            else if (line.StartsWith("record ", StringComparison.Ordinal)) records.Add((Read(s, line, LitInterface2.DrawLayout.Size), view));
        }
        return records;
    }

    /// <summary>The record a <c>record buffer offset size</c> line of the encoder's log names (M23b B0a), read from the ring.</summary>
    private static byte[] Read(Scene s, string line, int size)
    {
        var parts = line.Split(' ');
        var buffer = uint.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        var offset = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(size, int.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(0, offset % RecordArena.UniformAlignment);
        var chunk = s.Device.RingBuffers.Select((b, k) => (b, k)).First(x => x.b.Value == buffer).k;
        return s.Device.Ring.Chunk(chunk).AsSpan(offset, size).ToArray();
    }

    private static T At<T>(byte[] record, string member, int element = 0) where T : struct =>
        MemoryMarshal.Read<T>(record.AsSpan(LitInterface2.DrawLayout.OffsetOf(member) + element * Marshal.SizeOf<T>()));

    [Fact]
    public void A_lit_draw_with_a_v2_twin_writes_records_and_push_constants_instead_of_uniforms_and_texture_units()
    {
        var s = Make();
        // Values the engine writes between frames (LitShader's upload, a surface's values) wait in the v1 block.
        s.Lit.Set(s.Lit.Find("alphaCutoff"), 0.25f);
        s.Lit.Set(s.Lit.Find("viewPos"), new Vector3(1, 2, 3));
        s.Lit.ViewVersion++;
        s.Depth.Set(s.Depth.Find("alphaCutoff"), 0.5f);
        var albedo = s.Device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "albedo"));
        var draws = new MeshDraw();
        GpuInterop.Recorder = s.Recorder;
        List<(byte[] Draw, byte[]? View)> records;
        try
        {
            var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
            s.Recorder.Begin(frame);
            Assert.True(ShadowAtlasPass.Begin(draws, s.Device, s.Atlas));
            ShadowAtlasPass.SetTile(draws, Matrix4x4.CreateLookAt(new Vector3(5, 10, 5), Vector3.Zero, Vector3.UnitY), Matrix4x4.CreateOrthographic(20, 20, 0.1f, 50),
                ShadowAtlasPass.Tile(0, 2, 512));
            draws.Draw(s.Mesh, s.Depth, Transform, Color.White, [new TextureBinding(TextureUnits.Albedo, s.Device.White)], twoSided: false);
            draws.EndCamera();
            Assert.True(draws.BeginCamera(s.Device, s.Color, s.DepthTarget, Target, CameraView(s.Device), fullTarget: true, clearColor: new Color(10, 20, 30)));
            draws.SetShadowMaps(s.Atlas, default);
            draws.Draw(s.Mesh, s.Lit, Transform, new Color(255, 128, 0), [new TextureBinding(TextureUnits.Albedo, albedo)], twoSided: false);
            draws.Draw(s.Mesh, s.Lit, Transform, new Color(255, 128, 0), [new TextureBinding(TextureUnits.Albedo, albedo)], twoSided: false);
            draws.EndCamera();
            s.Recorder.Execute();
            records = Records(s);
            s.Device.EndFrame(frame);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }

        Assert.True(s.Recorder.LastFrameUsedGraph, string.Join("; ", s.Recorder.Graph.Errors));
        Assert.Equal(3, draws.V2Draws);
        Assert.Equal(0, s.Recorder.LastPushConstants); // M23b B0a: the records are bound as uniforms, nothing pushed
        Assert.Equal(3, s.V2.Log.Count(l => l.StartsWith("record ", StringComparison.Ordinal)));
        // No per-draw texture units or uniform blocks: the draws' values are in their records.
        Assert.DoesNotContain(s.V2.Log, l => l.StartsWith("textures", StringComparison.Ordinal) || l == "uniforms");
        // The camera's pass declares the atlas the shadow pass wrote, though no v1 binding names it.
        Assert.Contains(Enumerable.Range(0, s.Recorder.Graph.PassCount).Select(s.Recorder.Graph.DescribePass),
            p => p.StartsWith("Render camera", StringComparison.Ordinal) && p.Contains("Sampled:atlas", StringComparison.Ordinal));

        Assert.Equal(3, records.Count);
        var (shadow, shadowView) = records[0];
        Assert.Null(shadowView); // depth programs read no view constants
        Assert.Equal(0.5f, At<float>(shadow, "alphaCutoff"));
        var (lit, view) = records[1];
        Assert.NotNull(view);
        Assert.Equal(new Vector3(1, 2, 3), MemoryMarshal.Read<Vector3>(view.AsSpan(s.Lit.V2!.ViewLayout!.OffsetOf("viewPos"))));
        Assert.Equal(1, s.V2.Log.Count(l => l.StartsWith("view ", StringComparison.Ordinal))); // set once for the pass's two lit draws
        Assert.Equal(s.Lit.V2.ViewLayout.Size, view.Length);
        // The matrices are v1's, stored as GLSL reads them (the transpose of raylib's order).
        var camera = CameraView(s.Device);
        var (_, mvp, _) = RaylibMath.MeshMatrices(Transform, camera.View, camera.Projection, true);
        Assert.Equal(Matrix4x4.Transpose(mvp), At<Matrix4x4>(lit, "mvp"));
        Assert.Equal(new Vector4(1f, 128 / 255f, 0f, 1f), At<Vector4>(lit, "colDiffuse"));
        Assert.Equal(0.25f, At<float>(lit, "alphaCutoff"));
        Assert.Equal(0, At<int>(lit, "instancing"));
        Assert.Equal(new Vector4(1, 0, 0, 0), At<Vector4>(lit, "yetiFragCoordFlip")); // an off-screen target counts rows as GL does
        Assert.Equal((int)s.V2.HeapIndexOf(albedo).Value, At<int>(lit, "yetiTextures", TextureUnits.Albedo));
        Assert.Equal((int)s.V2.HeapIndexOf(s.Atlas).Value, At<int>(lit, "yetiTextures", TextureUnits.ShadowMap));
        Assert.Equal((int)s.V2.HeapIndexOf(s.Device.White).Value, At<int>(lit, "yetiTextures", TextureUnits.Ibl)); // unbound: the black placeholder (white without one)
        Assert.Equal(-1, At<int>(lit, "yetiMotion")); // no G-buffer
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void Instanced_and_skinned_v2_draws_carry_their_flags_bones_and_motion()
    {
        var s = Make();
        s.Lit.Set(s.Lit.Find("yetiBoneOffset"), 42);
        var bones = s.Device.CreateTexture(new TextureDesc(768, 1, TextureFormat.Rgba32F, Name: "bones"));
        var previous = s.Device.CreateTexture(new TextureDesc(768, 1, TextureFormat.Rgba32F, Name: "previous bones"));
        var velocity = s.Device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Rg16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "velocity"));
        var surface = s.Device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "surface"));
        var motion = s.Device.CreateTexture(new TextureDesc(256, 4, TextureFormat.Rgba32F, Name: "motion"));
        s.Mesh.Bones = s.Device.CreateBuffer(new BufferDesc(24 * MeshGpu.BoneStride, BufferUsage.Vertex, Name: "bone stream"));
        var draws = new MeshDraw();
        GpuInterop.Recorder = s.Recorder;
        List<(byte[] Draw, byte[]? View)> records;
        try
        {
            var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
            s.Recorder.Begin(frame);
            Assert.True(draws.BeginCamera(s.Device, s.Color, s.DepthTarget, Target, CameraView(s.Device), fullTarget: true, clearColor: null,
                gbuffer: new GBufferTargets(velocity, surface, MotionView: 8, MotionData: motion, DitherPhase: 6949351)));
            draws.PreviousBones = previous;
            Span<InstanceData> instances = stackalloc InstanceData[3];
            for (var i = 0; i < instances.Length; i++) instances[i] = new InstanceData { World = Matrix4x4.CreateTranslation(i, 0, 0), Color = InstanceData.Pack(Color.White) };
            Assert.Equal(2, draws.DrawInstanced(s.Mesh, s.Lit, Color.White, [], twoSided: false, instances, maxPerDraw: 2));
            draws.BeginMotion(previousSlot: 12, previousBoneOffset: 7);
            draws.Draw(s.Mesh, s.Lit, Transform, Color.White, [new TextureBinding(TextureUnits.Bones, bones)], twoSided: false, skinned: true);
            draws.EndMotion();
            draws.EndCamera();
            s.Recorder.Execute();
            records = Records(s);
            s.Device.EndFrame(frame);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }

        Assert.True(s.Recorder.LastFrameUsedGraph, string.Join("; ", s.Recorder.Graph.Errors));
        Assert.Equal(2, records.Count); // one record for the batch's two draw calls, one for the skinned draw
        var instanced = records[0].Draw;
        Assert.Equal(1, At<int>(instanced, "instancing"));
        Assert.Equal(new[] { 8, -1, -1, 0 }, Enumerable.Range(0, 4).Select(i => At<int>(instanced, "yetiMotion", i))); // the camera's motion only
        Assert.Equal(new Vector4(1, 0, 6949351, 0), At<Vector4>(instanced, "yetiFragCoordFlip")); // the frame's dither phase (M24 A6b)
        var skinned = records[1].Draw;
        Assert.Equal(0, At<int>(skinned, "instancing"));
        Assert.Equal(42, At<int>(skinned, "yetiBoneOffset"));
        Assert.Equal((int)s.V2.HeapIndexOf(bones).Value, At<int>(skinned, "yetiTextures", TextureUnits.Bones));
        Assert.Equal((int)s.V2.HeapIndexOf(previous).Value, At<int>(skinned, "yetiTextures", TextureUnits.PreviousBones));
        Assert.Equal((int)s.V2.HeapIndexOf(motion).Value, At<int>(skinned, "yetiTextures", TextureUnits.MotionData));
        Assert.Equal(new[] { 8, 12, 7, 0 }, Enumerable.Range(0, 4).Select(i => At<int>(skinned, "yetiMotion", i)));
        Assert.Contains(s.V2.Log, l => l.StartsWith("render camera 3", StringComparison.Ordinal)); // the G-buffer pass: three colour targets
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void Cutouts_dither_only_while_temporal_anti_aliasing_runs()
    {
        var s = Make();
        var velocity = s.Device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Rg16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "velocity"));
        var surface = s.Device.CreateTexture(new TextureDesc(640, 480, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "surface"));
        var draws = new MeshDraw();
        var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
        foreach (var temporal in new[] { true, false })
        {
            // Phase 0 both times: it also occurs with temporal anti-aliasing.
            Assert.True(draws.BeginCamera(s.Device, s.Color, s.DepthTarget, Target, CameraView(s.Device), fullTarget: true, clearColor: null,
                gbuffer: new GBufferTargets(velocity, surface, Temporal: temporal)));
            Assert.Equal(temporal ? MeshDraw.CoverageDither : MeshDraw.CoverageAlphaTest, draws.CoverageMode);
            draws.EndCamera();
        }
        s.Device.EndFrame(frame);
    }

    // ------------------------------------------------------------------ terrain (M23 A6d)

    private const string TerrainVertex = """
        #version 330
        in vec3 vertexPosition;
        uniform mat4 matView;
        uniform mat4 matProjection;
        uniform sampler2D terrainHeight;
        uniform vec2 terrainChunk;
        uniform vec3 terrainOrigin;
        uniform vec2 terrainCell;
        void main() { gl_Position = matProjection * (matView * vec4(terrainOrigin + vertexPosition, 1.0)); }
        """;

    private const string TerrainFragment = """
        #version 330
        uniform sampler2D terrainHeight;
        uniform sampler2D layerAlbedo0;
        uniform vec4 layerTint[8];
        uniform int layerCount;
        uniform vec2 terrainCell;
        uniform vec3 viewPos;
        uniform int receiveShadows;
        out vec4 finalColor;
        void main() { finalColor = layerTint[0]; }
        """;

    [Fact]
    public void The_terrain_record_is_the_mesh_record_then_the_terrains_values()
    {
        var mesh = LitInterface2.DrawLayout;
        var terrain = LitInterface2.TerrainDrawLayout;
        for (var i = 0; i < mesh.Members.Count; i++) Assert.Equal(mesh.Offsets[i], terrain.Offsets[i]);
        Assert.Equal(608, terrain.OffsetOf("terrainOrigin"));
        Assert.Equal(620, terrain.OffsetOf("terrainBlend")); // packs into the vec3's last word
        Assert.Equal(640, terrain.OffsetOf("terrainCell"));
        Assert.Equal(688, terrain.OffsetOf("layerTint"));
        Assert.Equal(816, terrain.OffsetOf("layerParams"));
        Assert.Equal(944, terrain.Size);
        var glsl = LitInterface2.Terrain.Glsl;
        Assert.Contains("#define terrainChunk vec2(yetiPushF32(2), yetiPushF32(3))", glsl, StringComparison.Ordinal);
        Assert.Contains("#define terrainCell (yetiDraw.terrainCell)", glsl, StringComparison.Ordinal);
        Assert.Contains("#define terrainHeight yetiDrawTexture(0)", glsl, StringComparison.Ordinal);
        Assert.Contains("#define layerAlbedo3 6", glsl, StringComparison.Ordinal); // a unit number: terrain.frag's v2 branch builds the sampler
        Assert.Same(glsl, LitInterface2.Terrain.Include(LitInterface2.DrawInclude));
        Assert.Same(LitInterface2.LitGlsl, LitInterface2.Terrain.Include(LitInterface2.LitInclude));
        // A family's record must start with the mesh record (the engine's includes and MeshDraw's writer rely on it).
        Assert.Throws<ArgumentException>(() => new V2DrawInterface("bad", new Std430Layout("Bad", [new("a", UniformType.Float)]), [], "", []));
        foreach (var file in new[] { "terrain.vert", "terrain.frag" })
        {
            Assert.DoesNotContain("YETI_V2", LitShader.ReadResource(file), StringComparison.Ordinal);
            Assert.Contains("YETI_V2", LitShader.ReadResourceRaw(file), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Terrain_chunks_draw_with_one_record_per_instance_and_their_corner_in_push_constants()
    {
        var s = Make();
        var terrain = GpuProgram.Compile(s.Device, TerrainVertex, TerrainFragment, "", "terrain", out var log) ?? throw new InvalidOperationException(log);
        var depth = GpuProgram.Compile(s.Device, TerrainVertex, Fragment, "", "terrain depth", out log) ?? throw new InvalidOperationException(log);
        terrain.V2 = new V2Twin(s.V2.CreateShader2(new ShaderDesc2("", "", "terrain (v2)")).Shader, V2ProgramKind.Lit, false, terrain, "", LitInterface2.Terrain);
        depth.V2 = new V2Twin(s.V2.CreateShader2(new ShaderDesc2("", "", "terrain depth (v2)")).Shader, V2ProgramKind.Depth, false, depth, "",
            LitInterface2.Terrain);
        // TerrainKind's values wait in the blocks (pushed between frames, or staged in one).
        terrain.Set(terrain.Find("terrainCell"), new Vector2(2f, 3f));
        terrain.Set(terrain.Find("layerCount"), 1);
        terrain.Set(terrain.Find("viewPos"), new Vector3(4, 5, 6));
        terrain.ViewVersion++;
        var tint = terrain.Begin();
        tint.SetArray(terrain.Find("layerTint"), [new Vector4(0.5f, 0.25f, 1f, 1f)]);
        terrain.Push(tint);
        depth.Set(depth.Find("terrainCell"), new Vector2(2f, 3f));
        var heights = s.Device.CreateTexture(new TextureDesc(9, 9, TextureFormat.R32F, Name: "heights"));
        var albedo = s.Device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "layer"));
        var tiled = s.Device.GetSampler(SamplerDesc.TiledTrilinear);
        var vertices = s.Device.CreateBuffer(new BufferDesc(25 * 12, BufferUsage.Vertex, Name: "chunk grid"));
        var table = TerrainIndexTable.Build(4);
        var indices = s.Device.CreateBuffer(new BufferDesc(table.Indices.Length * 2, BufferUsage.Index, Name: "chunk indices"));
        var streams = new BufferSlice[1];
        TextureBinding[] textures = [new(TextureUnits.TerrainHeight, heights), new(TextureUnits.TerrainAlbedo, albedo, tiled)];
        var draws = new MeshDraw();
        GpuInterop.Recorder = s.Recorder;
        List<(byte[] Draw, byte[]? View, uint X, uint Z)> chunks = [];
        try
        {
            var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
            s.Recorder.Begin(frame);
            // The shadow atlas: the depth twin, heights only.
            Assert.True(ShadowAtlasPass.Begin(draws, s.Device, s.Atlas));
            ShadowAtlasPass.SetTile(draws, Matrix4x4.CreateLookAt(new Vector3(5, 10, 5), Vector3.Zero, Vector3.UnitY), Matrix4x4.CreateOrthographic(20, 20, 0.1f, 50),
                ShadowAtlasPass.Tile(0, 2, 512));
            Assert.True(TerrainKind.BindChunksV2(draws, depth, vertices, 4, indices, table.Indices.Length, streams));
            draws.CustomRecordV2(textures.AsSpan(0, 1));
            TerrainKind.DrawChunkV2(draws, table, 4, 1, 2, 0, 0);
            draws.EndCamera();
            // The camera: two instances of one terrain, each with its own record; three chunks.
            Assert.True(draws.BeginCamera(s.Device, s.Color, s.DepthTarget, Target, CameraView(s.Device), fullTarget: true, clearColor: null));
            draws.SetShadowMaps(s.Atlas, default);
            Assert.True(TerrainKind.BindChunksV2(draws, terrain, vertices, 4, indices, table.Indices.Length, streams));
            Stage(terrain, "terrainOrigin", new Vector3(10, 0, 20));
            draws.CustomRecordV2(textures);
            TerrainKind.DrawChunkV2(draws, table, 4, 0, 0, 0, 0);
            TerrainKind.DrawChunkV2(draws, table, 4, 1, 0, 1, 3);
            Stage(terrain, "terrainOrigin", new Vector3(-10, 0, 20));
            draws.CustomRecordV2(textures);
            TerrainKind.DrawChunkV2(draws, table, 4, 0, 1, 0, 0);
            draws.EndCamera();
            s.Recorder.Execute();
            byte[]? view = null;
            uint[] words = [];
            foreach (var line in s.V2.Log)
            {
                if (line.StartsWith("render ", StringComparison.Ordinal)) view = null;
                else if (line.StartsWith("view ", StringComparison.Ordinal)) view = Convert.FromHexString(line["view ".Length..]);
                else if (line.StartsWith("push 0 16 ", StringComparison.Ordinal))
                    words = MemoryMarshal.Cast<byte, uint>(Convert.FromHexString(line["push 0 16 ".Length..])).ToArray();
                else if (line.StartsWith("record ", StringComparison.Ordinal))
                    chunks.Add((Read(s, line, LitInterface2.TerrainDrawLayout.Size), view, words[2], words[3])); // each chunk: its corner, then its record
            }
            s.Device.EndFrame(frame);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }

        Assert.True(s.Recorder.LastFrameUsedGraph, string.Join("; ", s.Recorder.Graph.Errors));
        Assert.Equal(4, draws.V2Draws);
        // No uniform pushes or texture units for the chunks: their values are in the records and push constants.
        Assert.DoesNotContain(s.V2.Log, l => l.StartsWith("textures", StringComparison.Ordinal) || l == "uniforms");
        Assert.Equal(4, chunks.Count);
        var layout = LitInterface2.TerrainDrawLayout;
        T At<T>(byte[] record, string member, int element = 0) where T : struct =>
            MemoryMarshal.Read<T>(record.AsSpan(layout.OffsetOf(member) + element * Marshal.SizeOf<T>()));
        // The shadow tile: the depth twin's record, no view constants.
        Assert.Null(chunks[0].View);
        Assert.Equal(new Vector2(2f, 3f), At<Vector2>(chunks[0].Draw, "terrainCell"));
        Assert.Equal((4f, 8f), (BitConverter.UInt32BitsToSingle(chunks[0].X), BitConverter.UInt32BitsToSingle(chunks[0].Z)));
        // The camera's chunks: the corner per chunk, the record per instance.
        Assert.Equal(new[] { (0f, 0f), (4f, 0f), (0f, 4f) }, chunks.Skip(1).Select(c => (BitConverter.UInt32BitsToSingle(c.X), BitConverter.UInt32BitsToSingle(c.Z))));
        Assert.Equal(chunks[1].Draw, chunks[2].Draw);
        Assert.Equal(new Vector3(10, 0, 20), At<Vector3>(chunks[1].Draw, "terrainOrigin"));
        Assert.Equal(new Vector3(-10, 0, 20), At<Vector3>(chunks[3].Draw, "terrainOrigin"));
        var lit = chunks[1].Draw;
        Assert.Equal(1, At<int>(lit, "layerCount"));
        Assert.Equal(new Vector4(0.5f, 0.25f, 1f, 1f), At<Vector4>(lit, "layerTint"));
        Assert.Equal((int)s.V2.HeapIndexOf(heights).Value, At<int>(lit, "yetiTextures", TextureUnits.TerrainHeight));
        Assert.Equal((int)s.V2.CombinedHeapIndexOf(albedo, tiled).Value, At<int>(lit, "yetiTextures", TextureUnits.TerrainAlbedo)); // with the layer's repeat sampler
        Assert.Equal((int)s.V2.HeapIndexOf(s.Atlas).Value, At<int>(lit, "yetiTextures", TextureUnits.ShadowMap));
        var camera = CameraView(s.Device);
        Assert.Equal(Matrix4x4.Transpose(camera.View), At<Matrix4x4>(lit, "matView"));
        Assert.NotNull(chunks[1].View);
        Assert.Equal(new Vector3(4, 5, 6), MemoryMarshal.Read<Vector3>(chunks[1].View.AsSpan(terrain.V2.ViewLayout!.OffsetOf("viewPos"))));
        Assert.Equal(1, draws.ArenaFor(LitInterface2.Terrain).Slices);
        Assert.Empty(s.Device.Validate());
    }

    // ------------------------------------------------------------------ sky and IBL (M23 A6d)

    private const string FilterFragment = """
        #version 330
        in vec2 fragNdc;
        uniform sampler2D texture0;
        uniform int mode;
        uniform float roughness;
        uniform float sourceSize;
        uniform int samples;
        out vec4 finalColor;
        void main() { finalColor = texture(texture0, fragNdc) * roughness; }
        """;

    [Fact]
    public void The_sky_and_ibl_records_are_the_mesh_record_then_their_uniforms()
    {
        var sky = LitInterface2.SkyDrawLayout;
        Assert.Equal(608, sky.OffsetOf("invViewProj"));
        Assert.Equal(684, sky.OffsetOf("mode"));
        Assert.Equal(768, sky.OffsetOf("fog"));
        Assert.Equal(784, sky.Size);
        Assert.Equal(608, LitInterface2.IblDrawLayout.OffsetOf("mode")); // right after the mesh record's last word (M24 A1: it ends on 16 now)
        Assert.Contains("#define panorama yetiDrawTexture(5)", LitInterface2.Sky.Glsl, StringComparison.Ordinal);
        Assert.Contains("#define texture0 yetiDrawTexture(0)", LitInterface2.Ibl.Glsl, StringComparison.Ordinal);
        foreach (var file in new[] { "sky.vert", "sky.frag", "ibl_filter.frag" })
        {
            Assert.DoesNotContain("YETI_V2", LitShader.ReadResource(file), StringComparison.Ordinal);
            Assert.Contains("YETI_V2", LitShader.ReadResourceRaw(file), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Fullscreen_v2_draws_write_a_record_per_draw_and_declare_their_source_to_the_graph()
    {
        var s = Make();
        var filter = GpuProgram.Compile(s.Device, Vertex, FilterFragment, "", "ibl filter", out var log) ?? throw new InvalidOperationException(log);
        filter.V2 = new V2Twin(s.V2.CreateShader2(new ShaderDesc2("", "", "ibl filter (v2)")).Shader, V2ProgramKind.Plain, false, filter, "", LitInterface2.Ibl);
        var pass = new FullscreenPassV2(LitInterface2.Ibl);
        var atlas = s.Device.CreateTexture(new TextureDesc(256, 128, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "ibl atlas"));
        var env = s.Device.CreateTexture(new TextureDesc(128, 128, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "environment"));
        var linear = s.Device.GetSampler(SamplerDesc.ClampedLinear);
        GpuInterop.Recorder = s.Recorder;
        var records = new List<byte[]>();
        try
        {
            var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
            s.Recorder.Begin(frame);
            // An earlier pass writes the environment the filter reads (the capture).
            s.Recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(env, LoadOp.Clear), default, Name: "sky capture"));
            s.Recorder.EndRenderPass();
            s.Recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(atlas, LoadOp.Clear), default, Name: "ibl filter"));
            var list = FullscreenPassV2.For(s.Recorder, filter);
            Assert.NotNull(list);
            pass.Begin(s.Recorder, list, filter, new TargetFormats(TextureFormat.Rgba16F), new RectI(0, 0, 128, 128), [new TextureBinding(0, env, linear)]);
            foreach (var r in new[] { 0.25f, 0.5f })
            {
                var w = filter.Begin();
                w.Set(filter.Find("roughness"), r);
                w.Set(filter.Find("samples"), 48);
                filter.Stage(w);
                pass.Draw(s.Recorder, list, filter, s.Device.Frame);
            }
            s.Recorder.EndRenderPass();
            s.Recorder.Execute();
            foreach (var line in s.V2.Log.Where(l => l.StartsWith("record ", StringComparison.Ordinal))) records.Add(Read(s, line, LitInterface2.IblDrawLayout.Size));
            s.Device.EndFrame(frame);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        Assert.True(s.Recorder.LastFrameUsedGraph, string.Join("; ", s.Recorder.Graph.Errors));
        Assert.Equal(2, pass.Draws);
        Assert.DoesNotContain(s.V2.Log, l => l.StartsWith("textures", StringComparison.Ordinal) || l == "uniforms");
        Assert.Contains(Enumerable.Range(0, s.Recorder.Graph.PassCount).Select(s.Recorder.Graph.DescribePass),
            p => p.StartsWith("Render ibl filter", StringComparison.Ordinal) && p.Contains("Sampled:environment", StringComparison.Ordinal));
        Assert.Equal(2, records.Count);
        var layout = LitInterface2.IblDrawLayout;
        Assert.Equal(0.25f, MemoryMarshal.Read<float>(records[0].AsSpan(layout.OffsetOf("roughness"))));
        Assert.Equal(0.5f, MemoryMarshal.Read<float>(records[1].AsSpan(layout.OffsetOf("roughness"))));
        Assert.Equal(48, MemoryMarshal.Read<int>(records[1].AsSpan(layout.OffsetOf("samples"))));
        Assert.Equal((int)s.V2.CombinedHeapIndexOf(env, linear).Value, MemoryMarshal.Read<int>(records[0].AsSpan(layout.OffsetOf("yetiTextures")))); // with its sampler
        Assert.Empty(s.Device.Validate());
        // Without a twin, or on a list that can't draw v2 programs, the v1 FullscreenPass draws.
        filter.V2 = null;
        Assert.Null(FullscreenPassV2.For(s.Recorder, filter));
    }

    // ------------------------------------------------------------------ batch programs: the post stack (M23 A6d)

    [Fact]
    public void The_b5a_families_carry_the_features_values_and_heap_slots()
    {
        // M23b B5a: the foliage record extends the mesh record with the wind; the particle draw's carries the clusters, the
        // fog and its buffers by heap index; the feature kernels' records hold 16 storage slots and their own includes' uniforms.
        var foliage = LitInterface2.Foliage.Layout;
        Assert.Equal(LitInterface2.DrawLayout.Offsets[0], foliage.Offsets[0]);
        Assert.Equal(32 * 16, foliage.Strides[foliage.IndexOf("foliageInteractors")] * 32);
        Assert.Contains("#define foliageWind (yetiDraw.foliageWind)", LitInterface2.Foliage.Glsl, StringComparison.Ordinal);
        var particles = BatchInterface2.ParticleFamily;
        Assert.True(particles.Layout.IndexOf("yetiBuffers") >= 0 && particles.Layout.IndexOf("yetiFogImage") >= 0 && particles.Layout.IndexOf("yetiClustered") >= 0);
        Assert.Equal(["texture0"], particles.Samplers!);
        Assert.DoesNotContain("#define yetiBuffers", particles.Glsl, StringComparison.Ordinal);
        var scatter = BatchInterface2.KernelFamily("fog_scatter.comp", FroxelFog.KernelInclude);
        Assert.True(scatter.Layout.IndexOf("yetiClustered") >= 0 && scatter.Layout.IndexOf("prevViewProj") >= 0 && scatter.Layout.IndexOf("eye") >= 0);
        Assert.Equal(16, BatchInterface2.KernelSlots);
        // M23b B5b: and the light clusters' build.
        Assert.Equal(FroxelFog.KernelFiles.Length + GpuFoliage.KernelFiles.Length + GpuParticles.KernelFiles.Length + 1, BatchInterface2.FeatureKernels().Count());
        foreach (var (file, _) in BatchInterface2.FeatureKernels())
        {
            Assert.DoesNotContain("YETI_V2", LitShader.ReadResource(file), StringComparison.Ordinal);
            Assert.Contains("YETI_V2", LitShader.ReadResourceRaw(file), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_b5b_families_extend_the_mesh_record_and_the_cluster_kernel_names_its_buffers()
    {
        // M23b B5b: the decal, impostor and bake records start with the mesh record (MeshDraw writes them) and copy their own
        // values from the v1 block; the cluster build's kernel record carries its uniforms and the storage slots.
        foreach (var family in (V2DrawInterface[])[LitInterface2.Decal, LitInterface2.Impostor, LitInterface2.ImpostorBake])
        {
            Assert.True(family.MeshPrefix);
            for (var i = 0; i < LitInterface2.DrawLayout.Members.Count; i++) Assert.Equal(LitInterface2.DrawLayout.Offsets[i], family.Layout.Offsets[i]);
        }
        Assert.Contains(LitInterface2.Decal.FromBlock, i => LitInterface2.Decal.Layout.Members[i].Name == "decalInverse");
        Assert.Contains(LitInterface2.Impostor.FromBlock, i => LitInterface2.Impostor.Layout.Members[i].Name == "impostorGrid");
        Assert.Contains(LitInterface2.ImpostorBake.FromBlock, i => LitInterface2.ImpostorBake.Layout.Members[i].Name == "bakeNormals");
        var clusters = BatchInterface2.KernelFamily(ClusteredLights.KernelFile);
        foreach (var name in (string[])["view", "inverseProjection", "grid", "depth", "viewProj", "shadowLights", "yetiBuffers"])
            Assert.True(clusters.Layout.IndexOf(name) >= 0, name);
        Assert.Contains(BatchInterface2.FeatureKernels(), k => k.File == ClusteredLights.KernelFile);
    }

    [Fact]
    public void A_batch_family_is_generated_from_the_programs_v1_declarations()
    {
        var family = BatchInterface2.Family(BatchInterface2.PostVertex, "post_final.frag");
        Assert.Same(family, BatchInterface2.Family(BatchInterface2.PostVertex, "post_final.frag")); // cached: the engine and the seed tool agree
        Assert.False(family.MeshPrefix);
        var layout = family.Layout;
        foreach (var name in new[] { "mvp", "exposure", "toneMapper", "viewRect", "invProjection", "tint", "yetiTextures", "yetiFragCoordFlip" })
            Assert.True(layout.IndexOf(name) >= 0, name);
        Assert.Equal(-1, layout.IndexOf("flipFacing")); // the platform's uniforms aren't copied
        Assert.Equal(-1, layout.IndexOf("yetiSamplers")); // M23b B0a: combined heap slots carry the sampler
        Assert.Contains("#define yetiDrawTexture(slot) yetiHeapCombined[yetiDraw.yetiTextures[slot]]", family.Glsl, StringComparison.Ordinal);
        Assert.Equal(["texture0", "bloomTex", "aoTex", "exposureTex", "dofTex", "depthTex", "dirtTex"], family.Samplers!);
        Assert.Contains("#define bloomTex yetiDrawTexture(1)", family.Glsl, StringComparison.Ordinal);
        Assert.Contains("#define toneMapper (yetiDraw.toneMapper)", family.Glsl, StringComparison.Ordinal);
        Assert.Contains("#define YETI_V2_TARGET 1", family.Include(ShaderPreprocessor.PlatformInclude), StringComparison.Ordinal);
        Assert.Equal(BatchInterface2.PostFragments.Length + 2, BatchInterface2.Programs().Count()); // and the default 2D shader, the GPU particles' draw (M23b B5a)
        foreach (var file in BatchInterface2.PostFragments.Append(BatchInterface2.PostVertex))
        {
            Assert.DoesNotContain("YETI_V2", LitShader.ReadResource(file), StringComparison.Ordinal);
            Assert.Contains("YETI_V2", LitShader.ReadResourceRaw(file), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Batch_draws_with_a_v2_twin_write_a_record_per_draw_call_and_declare_their_textures()
    {
        var s = Make();
        var family = BatchInterface2.Family(BatchInterface2.PostVertex, "bloom_up.frag");
        var program = GpuProgram.Compile(s.Device, LitShader.ReadResource(BatchInterface2.PostVertex), LitShader.ReadResource("bloom_up.frag"), "", "bloom up",
            out var log) ?? throw new InvalidOperationException(log);
        program.V2 = new V2Twin(s.V2.CreateShader2(new ShaderDesc2("", "", "bloom up (v2)")).Shader, V2ProgramKind.Plain, false, program, "", family);
        Assert.Equal([program.FindTexture("texture0")], program.V2.SamplerUnits!);
        var mip = s.Device.CreateTexture(new TextureDesc(64, 32, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "bloom mip"));
        var larger = s.Device.CreateTexture(new TextureDesc(128, 64, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "larger mip"));
        var batch = new Batch2D(s.Device);
        GpuInterop.Recorder = s.Recorder;
        var records = new List<byte[]>();
        try
        {
            var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
            s.Recorder.Begin(frame);
            s.Recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(mip, LoadOp.Clear), default, Name: "bloom down"));
            s.Recorder.EndRenderPass();
            var surface = RenderSurface.Target(larger, default, 128, 64, 128, 64);
            var section = Batch2D.ForSurface(surface.WithClear(null)) with { ExternalPass = true };
            s.Recorder.BeginRenderPass(section.Pass);
            batch.Begin(section);
            batch.SetShader(program);
            var w = program.Begin();
            w.Set(program.Find("radius"), 1.5f);
            w.Set(program.Find("texelSize"), new Vector2(1f / 64, 1f / 32));
            program.Stage(w);
            Shapes2D.TexturePro(batch, new TextureView(mip, 64, 32), new Rect(0, 0, 64, 32), new Rect(0, 0, 128, 64), Vector2.Zero, 0f, Color.White);
            batch.End();
            s.Recorder.EndRenderPass();
            s.Recorder.Execute();
            foreach (var line in s.V2.Log.Where(l => l.StartsWith("record ", StringComparison.Ordinal))) records.Add(Read(s, line, family.Layout.Size));
            s.Device.EndFrame(frame);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        Assert.True(s.Recorder.LastFrameUsedGraph, string.Join("; ", s.Recorder.Graph.Errors));
        Assert.Equal(1, batch.V2DrawCalls);
        Assert.DoesNotContain(s.V2.Log, l => l.StartsWith("textures", StringComparison.Ordinal) || l == "uniforms");
        // The pass reads the mip an earlier pass wrote, through the heap: declared to the graph.
        Assert.Contains(Enumerable.Range(0, s.Recorder.Graph.PassCount).Select(s.Recorder.Graph.DescribePass), p => p.Contains("Sampled:bloom mip", StringComparison.Ordinal));
        var record = Assert.Single(records);
        var layout = family.Layout;
        Assert.Equal(1.5f, MemoryMarshal.Read<float>(record.AsSpan(layout.OffsetOf("radius"))));
        Assert.Equal(new Vector2(1f / 64, 1f / 32), MemoryMarshal.Read<Vector2>(record.AsSpan(layout.OffsetOf("texelSize"))));
        Assert.NotEqual(Matrix4x4.Identity, MemoryMarshal.Read<Matrix4x4>(record.AsSpan(layout.OffsetOf("mvp")))); // the batch's ortho, from the block
        Assert.Equal((int)s.V2.HeapIndexOf(mip).Value, MemoryMarshal.Read<int>(record.AsSpan(layout.OffsetOf("yetiTextures")))); // texture0's slot
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void The_default_2d_shaders_twin_draws_each_draw_call_with_its_texture_and_lines_as_quads_in_ndc()
    {
        var s = Make();
        var batch = new Batch2D(s.Device);
        var a = s.Device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "glyphs"));
        var b = s.Device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, Name: "sprite"));
        var target = s.Device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "ui"));
        var family = Batch2D.DefaultFamily;
        Assert.Equal(["texture0"], family.Samplers!);
        Assert.True(family.Layout.IndexOf("mvp") >= 0 && family.Layout.IndexOf("colDiffuse") >= 0);
        GpuInterop.Recorder = s.Recorder;
        var records = new List<byte[]>();
        try
        {
            var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
            s.Recorder.Begin(frame);
            batch.Begin(Batch2D.ForSurface(RenderSurface.Target(target, default, 64, 64, 64, 64)));
            var program = batch.DefaultProgram!;
            program.V2 = new V2Twin(s.V2.CreateShader2(new ShaderDesc2("", "", "batch2d (v2)")).Shader, V2ProgramKind.Plain, false, program, "", family);
            Shapes2D.TexturePro(batch, new TextureView(a, 4, 4), new Rect(0, 0, 4, 4), new Rect(0, 0, 16, 16), Vector2.Zero, 0f, Color.White);
            Shapes2D.TexturePro(batch, new TextureView(b, 4, 4), new Rect(0, 0, 4, 4), new Rect(16, 0, 16, 16), Vector2.Zero, 0f, Color.White);
            Shapes2D.CircleLinesV(batch, new Vector2(40, 40), 8f, Color.White);
            batch.End();
            s.Recorder.Execute();
            foreach (var line in s.V2.Log.Where(l => l.StartsWith("record ", StringComparison.Ordinal))) records.Add(Read(s, line, family.Layout.Size));
            s.Device.EndFrame(frame);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
        Assert.True(s.Recorder.LastFrameUsedGraph, string.Join("; ", s.Recorder.Graph.Errors));
        Assert.Equal(3, batch.V2DrawCalls);
        Assert.DoesNotContain(s.V2.Log, l => l.StartsWith("textures", StringComparison.Ordinal) || l == "uniforms");
        Assert.Equal(3, records.Count);
        int Slot0(byte[] r) => MemoryMarshal.Read<int>(r.AsSpan(family.Layout.OffsetOf("yetiTextures")));
        Matrix4x4 Mvp(byte[] r) => MemoryMarshal.Read<Matrix4x4>(r.AsSpan(family.Layout.OffsetOf("mvp")));
        Assert.Equal((int)s.V2.HeapIndexOf(a).Value, Slot0(records[0]));
        Assert.Equal((int)s.V2.HeapIndexOf(b).Value, Slot0(records[1]));
        Assert.Equal(Mvp(records[0]), Mvp(records[1])); // the surface's ortho
        Assert.Equal(Matrix4x4.Identity, Mvp(records[2])); // the lines' quads are expanded in NDC, as on v1
        Assert.Equal(Vector4.One, MemoryMarshal.Read<Vector4>(records[2].AsSpan(family.Layout.OffsetOf("colDiffuse"))));
        Assert.Empty(s.Device.Validate());
    }

    [Fact]
    public void Kernel_families_come_from_the_v1_declarations_and_v2_dispatches_declare_their_reads_in_compute_passes()
    {
        var family = BatchInterface2.KernelFamily("exposure_adapt.comp");
        foreach (var name in new[] { "meterRange", "evRange", "keep", "speed", "snap", "yetiBuffers", "yetiImages" })
            Assert.True(family.Layout.IndexOf(name) >= 0, name);
        Assert.Equal(["previous"], family.Samplers!);
        Assert.Contains("#define previous yetiDrawTexture(0)", family.Glsl, StringComparison.Ordinal);
        foreach (var file in BatchInterface2.PostKernels)
        {
            Assert.DoesNotContain("YETI_V2", LitShader.ReadResource(file), StringComparison.Ordinal);
            Assert.Contains("YETI_V2", LitShader.ReadResourceRaw(file), StringComparison.Ordinal);
        }

        // The recorder takes push constants and heap uses in compute passes (M23 A6d) and declares the heap reads.
        var s = Make();
        var bins = s.Device.CreateBuffer(new BufferDesc(1024, BufferUsage.Storage, Name: "bins"));
        var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
        s.Recorder.Begin(frame);
        s.Recorder.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(s.Color, LoadOp.Clear), default, Name: "camera"));
        s.Recorder.EndRenderPass();
        s.Recorder.BeginComputePass([StorageBinding.Of(0, bins)], "exposure histogram");
        s.Recorder.UseHeap([HeapUse.Sampled(s.Color)]);
        s.Recorder.PushConstants([7, 0, 0, 0, 3, 0, 0, 0]);
        s.Recorder.Dispatch(4, 4);
        s.Recorder.EndComputePass();
        s.Recorder.Execute();
        s.Device.EndFrame(frame);
        Assert.True(s.Recorder.LastFrameUsedGraph, string.Join("; ", s.Recorder.Graph.Errors));
        Assert.Contains(Enumerable.Range(0, s.Recorder.Graph.PassCount).Select(s.Recorder.Graph.DescribePass),
            p => p.Contains("exposure histogram", StringComparison.Ordinal) && p.Contains("Sampled:scene", StringComparison.Ordinal));
        Assert.Contains("push 0 8 0700000003000000", s.V2.Log);
        Assert.Throws<InvalidOperationException>(() => s.Recorder.PushConstants([0, 0, 0, 0])); // outside any pass
    }

    /// <summary>A value written as TerrainKind writes it in a v2 camera: into the block only (<see cref="GpuProgram.Stage"/>).</summary>
    private static void Stage(GpuProgram program, string member, Vector3 value)
    {
        var w = program.Begin();
        w.Set(program.Find(member), value);
        program.Stage(w);
    }

    [Fact]
    public void Programs_without_a_twin_and_lists_that_cant_draw_v2_keep_the_v1_path()
    {
        var s = Make();
        var custom = GpuProgram.Compile(s.Device, Vertex, Fragment, "", "custom", out var log) ?? throw new InvalidOperationException(log);
        var draws = new MeshDraw();
        var frame = s.Device.BeginFrame(Target.Width, Target.Height)!;
        // Straight to the recording device (no recorder): a v1 list.
        Assert.True(draws.BeginCamera(s.Device, s.Color, s.DepthTarget, Target, CameraView(s.Device), fullTarget: true, clearColor: null));
        draws.Draw(s.Mesh, s.Lit, Transform, Color.White, [new TextureBinding(TextureUnits.Albedo, s.Device.White)], twoSided: false);
        draws.Draw(s.Mesh, custom, Transform, Color.White, [new TextureBinding(TextureUnits.Albedo, s.Device.White)], twoSided: false);
        draws.EndCamera();
        s.Device.EndFrame(frame);
        Assert.Equal(0, draws.V2Draws);
        Assert.Equal(2, draws.DeviceDraws);
        Assert.Equal(2, s.Device.Commands.Count(c => c.Kind == RecordedKind.BindTextures));
    }
}
