using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S7c (D-073): skinning on the device, recorded without a GPU. The bone texture goes up once per frame through the
/// frame's command list before its first pass; skinned meshes bind their bone stream (u8×4 indices at location 6,
/// float×4 weights at 7) and the bone texture on unit 13; skinned instancing reads each entity's bone offset from the
/// combined instance stream (matrix, colour, bone offset at location 15; stride 72). CPU skinning matches raylib's
/// <c>UpdateModelAnimation</c> bit for bit; the device self-test checks that against raylib itself.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class SkinningDeviceTests
{
    private const string Vertex = """
        #version 330
        in vec3 vertexPosition;
        in vec3 vertexNormal;
        in vec4 vertexBoneIndices;
        in vec4 vertexBoneWeights;
        in mat4 instanceTransform;
        in vec4 instanceColor;
        in float instanceBoneOffset;
        uniform sampler2D yetiBones;
        uniform int yetiBoneOffset;
        uniform mat4 mvp;
        uniform mat4 matModel;
        uniform mat4 matNormal;
        uniform mat4 matView;
        uniform mat4 matProjection;
        uniform int instancing;
        void main()
        {
            int b = instancing != 0 ? int(instanceBoneOffset) : yetiBoneOffset;
            vec4 row = texelFetch(yetiBones, ivec2(b + int(vertexBoneIndices.x), 0), 0) * vertexBoneWeights.x;
            gl_Position = mvp * vec4(vertexPosition + row.xyz, 1.0);
        }
        """;

    private const string Fragment = """
        #version 330
        uniform vec4 colDiffuse;
        out vec4 finalColor;
        void main() { finalColor = colDiffuse; }
        """;

    private static readonly RectI Target = new(0, 0, 320, 240);

    private static ViewState View() => ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(2, 3, 8), Vector3.Zero, Vector3.UnitY),
        Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 100f), false, GpuConventions.OpenGl, Target, null);

    private static Vector4[] Rows(int bones, float value)
    {
        var rows = new Vector4[bones * SkinningMath.RowsPerBone];
        rows.AsSpan().Fill(new Vector4(value));
        return rows;
    }

    private static MeshGpu SkinnedMesh(RecordingDevice device)
    {
        var mesh = new MeshGpu { VertexCount = 24, IndexCount = 36 };
        mesh.Streams[0] = device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex));
        mesh.Streams[2] = device.CreateBuffer(new BufferDesc(24 * 12, BufferUsage.Vertex));
        mesh.Indices = device.CreateBuffer(new BufferDesc(36 * 2, BufferUsage.Index));
        mesh.Bones = device.CreateBuffer(new BufferDesc(24 * MeshGpu.BoneStride, BufferUsage.Vertex));
        return mesh;
    }

    [Fact]
    public void The_bone_texture_goes_up_once_per_frame_before_the_first_pass()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var gpu = new GpuSkinning(null!);
            var program = GpuProgram.Compile(device, Vertex, Fragment, "", "skinned", out var log) ?? throw new InvalidOperationException(log);
            var mesh = SkinnedMesh(device);
            var draws = new MeshDraw();
            for (var frame = 1; frame <= 3; frame++)
            {
                // PostUpdate: the entities take their places in the bone texture; nothing reaches the device yet.
                gpu.Begin();
                Assert.Equal(0, gpu.Add(Rows(4, frame)));
                Assert.Equal(4, gpu.Add(Rows(30, frame)));
                gpu.Stage(frame);
                Assert.True(gpu.Pending);
                var before = device.Commands.Count;
                var cmd = device.BeginFrame(Target.Width, Target.Height)!;
                gpu.Flush(); // Render, first thing
                gpu.Flush(); // a second call in the frame uploads nothing
                Assert.False(gpu.Pending);
                draws.BeginCamera(device, default, default, Target, View(), true, null);
                draws.Draw(mesh, program, Matrix4x4.Identity, Color.White, [new TextureBinding(GpuSkinning.BoneSlot, gpu.Handle)], false, skinned: true);
                draws.EndCamera();
                device.EndFrame(cmd);

                var commands = device.Commands.Skip(before).ToList();
                var upload = Assert.Single(commands, c => c.Kind == RecordedKind.UpdateTexture);
                Assert.Equal(gpu.Handle.Value, upload.Handle);
                Assert.True(commands.IndexOf(upload) < commands.FindIndex(c => c.Kind == RecordedKind.BeginPass)); // before the first pass
                Assert.Equal(BoneTextureLayout.RowsUsed(34), upload.Rect.Height); // only the rows in use
                Assert.DoesNotContain(commands, c => c.Kind is RecordedKind.UploadTexture); // not a load-time upload
                var bind = commands.Last(c => c.Kind == RecordedKind.BindTextures);
                Assert.Contains(new TextureBinding(GpuSkinning.BoneSlot, gpu.Handle), bind.Textures); // unit 13
            }
            // A frame with no GPU-skinned entity uploads nothing.
            gpu.Begin();
            gpu.Stage(4);
            var empty = device.Commands.Count;
            var last = device.BeginFrame(Target.Width, Target.Height)!;
            gpu.Flush();
            device.EndFrame(last);
            Assert.DoesNotContain(device.Commands.Skip(empty), c => c.Kind == RecordedKind.UpdateTexture);
            Assert.Empty(device.Validate()); // no upload inside a pass, each region written once before it is read
            gpu.Unload();
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_bone_texture_alternates_only_where_motion_vectors_can_be_drawn(bool supported)
    {
        // The condition is the motion vectors' own (TAA or SSR loaded), not the device having compute.
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var gpu = new GpuSkinning(null!) { Motion = new MotionVectors { Supported = supported } };
            var handles = new List<GpuTexture>();
            var previous = new List<GpuTexture>();
            for (var frame = 1; frame <= 3; frame++)
            {
                gpu.Begin();
                gpu.Add(Rows(4, frame));
                gpu.Stage(frame);
                var cmd = device.BeginFrame(Target.Width, Target.Height)!;
                gpu.Flush();
                device.EndFrame(cmd);
                handles.Add(gpu.Handle);
                previous.Add(gpu.PreviousHandle);
            }
            if (supported)
            {
                Assert.NotEqual(handles[0], handles[1]);
                Assert.Equal(handles[0], handles[2]);  // two textures, alternating
                Assert.Equal(handles[0], previous[1]); // last frame's palette stays readable
                Assert.Equal(handles[1], previous[2]);
            }
            else
            {
                Assert.All(handles, h => Assert.Equal(handles[0], h)); // one texture, rewritten each frame
                Assert.All(previous, p => Assert.True(p.IsNull));
            }
            gpu.Unload();
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void A_skinned_mesh_binds_its_bone_stream_at_locations_6_and_7()
    {
        using var device = new RecordingDevice();
        var program = GpuProgram.Compile(device, Vertex, Fragment, "", "skinned", out var log) ?? throw new InvalidOperationException(log);
        Assert.Equal(6, program.FindInput("vertexBoneIndices"));
        Assert.Equal(7, program.FindInput("vertexBoneWeights"));
        Assert.Equal(15, program.FindInput("instanceBoneOffset"));
        var mesh = SkinnedMesh(device);
        var draws = new MeshDraw();
        var cmd = device.BeginFrame(Target.Width, Target.Height)!;
        draws.BeginCamera(device, default, default, Target, View(), true, null);
        draws.Draw(mesh, program, Matrix4x4.Identity, Color.White, [], false, skinned: true);
        draws.Draw(mesh, program, Matrix4x4.Identity, Color.White, [], false); // the bind pose: no bone stream
        draws.EndCamera();
        device.EndFrame(cmd);

        var pipelines = device.Commands.Where(c => c.Kind == RecordedKind.BindPipeline).Select(p => device.Describe(new GpuPipeline(p.Handle))).ToList();
        Assert.Equal(mesh.SkinnedLayout, pipelines[0].Layout);
        Assert.Equal(mesh.Layout, pipelines[1].Layout);
        var bones = pipelines[0].Layout.Streams[2];
        Assert.False(bones.PerInstance);
        Assert.Equal(20, bones.Stride);
        Assert.Equal([new VertexAttribute(6, VertexFormat.UByte4, 0), new VertexAttribute(7, VertexFormat.Float4, 4)], bones.Attributes.ToArray());
        var binds = device.Commands.Where(c => c.Kind == RecordedKind.BindVertexBuffers).ToList();
        Assert.Equal(new BufferSlice(mesh.Bones, 0, 24 * MeshGpu.BoneStride), binds[0].Slices[2]);
        Assert.Equal(2, binds[1].Slices.Length);
        Assert.Empty(device.Validate());
    }

    [Fact]
    public void Skinned_instancing_gives_every_instance_its_bone_offset()
    {
        using var device = new RecordingDevice();
        var program = GpuProgram.Compile(device, Vertex, Fragment, "", "skinned", out var log) ?? throw new InvalidOperationException(log);
        var mesh = SkinnedMesh(device);
        var draws = new MeshDraw();

        // Ten GPU-skinned entities of one model (gathered out of order), 37 bones each.
        var payloads = new AnimatedModelKind.Item[10];
        var run = new RenderItem3D[10];
        for (var i = 0; i < payloads.Length; i++)
        {
            payloads[i] = new AnimatedModelKind.Item
            {
                Transform = Matrix4x4.Transpose(Matrix4x4.CreateTranslation(i, 0, -i)), Model = 1, BoneOffset = (9 - i) * 37,
                Tint = new Color((byte)(20 * i), 128, 255, 255), ReceiveShadows = true,
            };
            run[i] = new RenderItem3D { Payload = 9 - i };
        }
        Assert.Equal(10, AnimatedModelKind.BatchEnd(run, payloads, 0, depth: false)); // one batch
        var instances = new InstanceData[10];
        AnimatedModelKind.FillInstances(run, payloads, instances, depth: false);

        var cmd = device.BeginFrame(Target.Width, Target.Height)!;
        draws.BeginCamera(device, default, default, Target, View(), true, null);
        var calls = draws.DrawInstanced(mesh, program, Color.White, [], false, instances, maxPerDraw: 4, skinned: true);
        draws.EndCamera();
        device.EndFrame(cmd);

        Assert.Equal(3, calls);
        Assert.Equal([(36, 4, 0, 0, 0), (36, 4, 0, 0, 4), (36, 2, 0, 0, 8)],
            device.Commands.Where(c => c.Kind == RecordedKind.DrawIndexed).Select(d => d.Counts).ToArray());
        var layout = device.Describe(new GpuPipeline(device.Commands.Single(c => c.Kind == RecordedKind.BindPipeline).Handle)).Layout;
        Assert.Equal(mesh.SkinnedInstancedLayout, layout);
        Assert.Equal(4, layout.Streams.Count); // position, normal, bones, instances
        var stream = layout.Streams[3];
        Assert.True(stream.PerInstance);
        Assert.Equal(72, stream.Stride);
        Assert.Equal(new VertexAttribute(15, VertexFormat.Float, 68), stream.Attributes[^1]);
        // The instance stream is bound after the bone stream.
        var transient = Assert.Single(device.Commands, c => c.Kind == RecordedKind.Transient);
        var instanceBind = device.Commands.Single(c => c.Kind == RecordedKind.BindVertexBuffers && c.Offset == 3);
        Assert.Equal(transient.Handle, instanceBind.Slices[0].Buffer.Value);

        // Every instance's record in the ring: its world matrix, tint and first bone (location 15, offset 68).
        var chunk = device.Ring.Chunk(0).AsSpan(transient.Offset, transient.Size);
        for (var k = 0; k < run.Length; k++)
        {
            ref readonly var p = ref payloads[run[k].Payload];
            var record = chunk.Slice(k * MeshDraw.InstanceStride, MeshDraw.InstanceStride);
            Assert.Equal((float)p.BoneOffset, MemoryMarshal.Read<float>(record[68..]));
            Assert.Equal(InstanceData.Pack(p.Tint), MemoryMarshal.Read<uint>(record[64..]));
            Assert.Equal(Matrix4x4.Transpose(p.Transform), MemoryMarshal.Read<Matrix4x4>(record));
        }
        Assert.Empty(device.Validate());
    }

    [Fact]
    public void Shadow_instances_are_white_but_keep_their_bones()
    {
        var payloads = new[] { new AnimatedModelKind.Item { BoneOffset = 5, Tint = Color.Red }, new AnimatedModelKind.Item { BoneOffset = 99, Tint = Color.Blue } };
        RenderItem3D[] run = [new() { Payload = 1 }, new() { Payload = 0 }];
        var instances = new InstanceData[2];
        AnimatedModelKind.FillInstances(run, payloads, instances, depth: true);
        Assert.Equal([99f, 5f], instances.Select(i => i.BoneOffset).ToArray());
        Assert.All(instances, i => Assert.Equal(uint.MaxValue, i.Color));
    }

    [Fact]
    public void The_bone_stream_interleaves_indices_and_weights()
    {
        byte[] indices = [1, 2, 3, 4, 250, 0, 7, 9];
        float[] weights = [0.5f, 0.25f, 0.25f, 0f, 1f, 0f, 0f, 0f];
        var data = GpuSkinning.Interleave(indices, weights);
        Assert.Equal(2 * MeshGpu.BoneStride, data.Length);
        Assert.Equal(indices[4..], data[20..24]);
        Assert.Equal(0.25f, BitConverter.ToSingle(data, 4 + 4));
        Assert.Equal(1f, BitConverter.ToSingle(data, 20 + 4));
    }

    [Fact]
    public unsafe void Cpu_skinning_follows_raylibs_math()
    {
        // raylib order: the translation is in M14/M24/M34, and a pose matrix scales, rotates, then translates.
        var rotation = Quaternion.CreateFromYawPitchRoll(0.4f, -0.2f, 0.7f);
        var pose = new BonePose(new Vector3(1, 2, 3), rotation, new Vector3(2, 1, 0.5f));
        var raylib = CpuSkinning.PoseMatrix(pose);
        var numerics = Matrix4x4.Transpose(pose.ToMatrix());
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++)
                Assert.True(MathF.Abs(raylib[r, c] - numerics[r, c]) < 1e-5f, $"[{r},{c}]");
        Assert.Equal(new Vector3(1, 2, 3), CpuSkinning.Transform(Vector3.Zero, raylib));
        // A one-keyframe clip slerps the pose with itself: the same rotation (raymath's nlerp branch renormalizes).
        var self = CpuSkinning.Slerp(rotation, rotation, 0f);
        Assert.True(MathF.Abs(Quaternion.Dot(self, rotation) - 1f) < 1e-6f);

        // Two vertices on two bones: the skinned positions are the weighted bone transforms, normals by the inverse transpose.
        float[] vertices = [1, 0, 0, 0, 1, 0];
        float[] normals = [0, 1, 0, 0, 0, 1];
        byte[] ids = [0, 1, 0, 0, 1, 0, 0, 0];
        float[] weights = [0.75f, 0.25f, 0, 0, 1, 0, 0, 0];
        var outV = new float[6];
        var outN = new float[6];
        Span<Matrix4x4> bones = stackalloc Matrix4x4[2];
        bones[0] = Matrix4x4.Identity;
        bones[1] = Matrix4x4.Identity;
        bones[1].M14 = 4; // translate x by 4
        bones[1].M22 = 2; // and scale y by 2
        Span<Matrix4x4> normalMatrices = [Matrix4x4.Transpose(RaylibMath.Invert(bones[0])), Matrix4x4.Transpose(RaylibMath.Invert(bones[1]))];
        var mesh = new MeshData { VertexCount = 2, Vertices = vertices, Normals = normals, AnimVertices = outV, AnimNormals = outN, BoneWeights = weights, BoneIndices = ids };
        Assert.True(CpuSkinning.SkinMesh(mesh, bones, normalMatrices, 2));
        Assert.Equal([0.75f * 1 + 0.25f * 5, 0, 0, 4, 2, 0], outV);
        Assert.Equal([0, 0.75f + 0.25f * 0.5f, 0, 0, 0, 1], outN);
    }
}
