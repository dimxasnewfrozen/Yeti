using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Backend;

/// <summary>
/// A smoke test for a real device (the debug switch <c>YETI_DEBUG_DEVICE_SELFTEST=1</c>, or Sandbox3D's hidden
/// <c>--device-selftest</c> flag): renders into a 64×64 off-screen target and reads it back. It covers buffer creation
/// and upload, a shader with uniforms pushed per draw, a pipeline, a cleared pass, a scissored <c>ClearRect</c>, an
/// indexed draw from the transient ring, readback, and deferred destruction. M22: with <see cref="GpuCaps.Compute"/>,
/// compute passes that fill a storage buffer and indirect arguments, then a storage texture and a 3D texture from it
/// (read back as read-only storage textures by a third),
/// read by an indirect draw (storage buffer and both textures in its fragment shader); without, they are reported
/// skipped. Needs a GPU: on the <see cref="RecordingDevice"/> the pixels are zeros and it fails.
/// <para>M23b B5c part 2: a device that draws v2 programs in its own passes (<see cref="ICommandListV2.DrawsV2"/>: the
/// native device, which has no v1 drawing path) runs the same passes, clears, uploads, readbacks, MRT, block-compressed
/// textures and unfed inputs with v2 twins of the programs (<see cref="Program"/>: values in push constants, textures by
/// heap index). Its compute case is the render graph's and the bindless heap's self-tests (v2 kernels dispatch in graph
/// passes only), so it is reported skipped here.</para>
/// </summary>
internal static class DeviceSelfTest
{
    /// <summary>
    /// The debug switch that asks for the self-test (<c>YETI_DEBUG_DEVICE_SELFTEST=1</c>): read by the client runner, and
    /// by a backend that has a self-test of its own to run when it makes its device (the native Vulkan backend, M23).
    /// </summary>
    internal const string Variable = "YETI_DEBUG_DEVICE_SELFTEST";

    /// <summary>Whether <see cref="Variable"/> asks for the self-test in this process.</summary>
    internal static bool Requested => Environment.GetEnvironmentVariable(Variable) == "1";

    private const int Size = 64;

    // Both go through ShaderPreprocessor: vertexPosition gets its location, main is wrapped, yeti_platform.glsl is generated.
    private const string VertexSource = """
        #version 330
        in vec2 vertexPosition;
        uniform vec2 offset;
        void main() { gl_Position = vec4(vertexPosition + offset, 0.0, 1.0); }
        """;

    private const string FragmentSource = """
        #version 330
        #include "yeti_platform.glsl"
        uniform vec4 color;
        uniform int coordMode;
        out vec4 finalColor;
        void main()
        {
            if (coordMode == 1) finalColor = vec4(yetiFragCoord().y >= 32.0 ? 1.0 : 0.0, 0.0, 0.0, 1.0);
            else finalColor = color;
        }
        """;

    private const string SampleSource = """
        #version 330
        uniform sampler2D texture0;
        out vec4 finalColor;
        void main() { finalColor = texture(texture0, vec2(0.5)); }
        """;

    // M22 S4: two colour outputs at explicit locations (the G-buffer passes' MRT).
    private const string TwoTargetsSource = """
        #version 330
        layout(location = 0) out vec4 first;
        layout(location = 1) out vec4 second;
        void main()
        {
            first = vec4(1.0, 0.0, 0.0, 1.0);
            second = vec4(0.0, 1.0, 0.0, 1.0);
        }
        """;

    // Reads the inputs a layout may leave unfed: vertexColor (location 3) and vertexTangent (location 4).
    private const string InputsVertexSource = """
        #version 330
        in vec2 vertexPosition;
        in vec4 vertexColor;
        in vec4 vertexTangent;
        uniform vec2 offset;
        uniform int which;
        out vec4 input0;
        void main()
        {
            input0 = which == 0 ? vertexColor : vertexTangent;
            gl_Position = vec4(vertexPosition + offset, 0.0, 1.0);
        }
        """;

    private const string InputsFragmentSource = """
        #version 330
        in vec4 input0;
        out vec4 finalColor;
        void main() { finalColor = input0; }
        """;

    // M22 (D-076): compute. Pass 1 fills values[i] = i * scale + bias and the indirect draw's arguments.
    internal const string ComputeFillSource = """
        #version 450
        layout(local_size_x = 64) in;
        layout(std430, binding = 0) buffer Values { uint values[]; };
        layout(std430, binding = 1) buffer Args { uint args[]; };
        uniform int scale;
        uniform int bias;
        void main()
        {
            uint i = gl_GlobalInvocationID.x;
            values[i] = i * uint(scale) + uint(bias);
            if (i == 0u) { args[0] = 3u; args[1] = 1u; args[2] = 0u; args[3] = 0u; }
        }
        """;

    // Pass 2 reads values read-only and writes a 2D storage image (green from values[1]) and a 2×2×2 volume (blue by slice).
    internal const string ComputeImageSource = """
        #version 450
        layout(local_size_x = 4, local_size_y = 4, local_size_z = 1) in;
        layout(std430, binding = 0) readonly buffer Values { uint values[]; };
        layout(rgba8, binding = 0) writeonly uniform image2D image;
        layout(rgba8, binding = 1) writeonly uniform image3D volume;
        void main()
        {
            ivec3 id = ivec3(gl_GlobalInvocationID);
            if (id.z == 0) imageStore(image, id.xy, vec4(0.0, float(values[1]) * 20.0 / 255.0, 0.0, 1.0));
            if (id.x < 2 && id.y < 2) imageStore(volume, id, vec4(0.0, 0.0, id.z == 1 ? 0.6 : 0.2, 1.0));
        }
        """;

    // Pass 3 reads both back as read-only storage textures (imageSize, imageLoad) into a buffer: what SDL_gpu binds as
    // sampled images (VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE), so the validation layers in CI check the descriptor types.
    internal const string ComputeProbeSource = """
        #version 450
        layout(local_size_x = 1) in;
        layout(rgba8, binding = 0) readonly uniform image2D image;
        layout(rgba8, binding = 1) readonly uniform image3D volume;
        layout(std430, binding = 0) buffer Probe { uint probe[]; };
        void main()
        {
            ivec2 s = imageSize(image);
            ivec3 v = imageSize(volume);
            probe[0] = uint(s.x * 10 + s.y);
            probe[1] = uint(v.x * 100 + v.y * 10 + v.z);
            probe[2] = uint(imageLoad(image, ivec2(3, 3)).g * 255.0 + 0.5);
            probe[3] = uint(imageLoad(volume, ivec3(1, 1, 1)).b * 255.0 + 0.5);
        }
        """;

    internal const string StorageVertexSource = """
        #version 450
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.0, 1.0); }
        """;

    // Reads the storage buffer, the storage image (sampled) and the volume's second slice.
    internal const string StorageFragmentSource = """
        #version 450
        layout(std430, binding = 0) readonly buffer Values { uint values[]; };
        uniform sampler2D texture0;
        uniform sampler3D volume;
        out vec4 finalColor;
        void main()
        {
            finalColor = vec4(float(values[5]) * 10.0 / 255.0, texture(texture0, vec2(0.5)).g, texture(volume, vec3(0.5, 0.5, 0.75)).b, 1.0);
        }
        """;

    /// <summary>The storage-reading program of the compute case, prepared for <paramref name="conventions"/>.</summary>
    internal static ShaderDesc StorageProgram(in GpuConventions conventions) => new(
        ShaderPreprocessor.Prepare(StorageVertexSource, ShaderStage.Vertex, "", _ => null, conventions),
        ShaderPreprocessor.Prepare(StorageFragmentSource, ShaderStage.Fragment, "", _ => null, conventions), "device self-test storage");

    /// <summary>The compute shaders of the compute case, prepared for <paramref name="conventions"/>.</summary>
    internal static ComputeShaderDesc[] ComputePrograms(in GpuConventions conventions) =>
    [
        new(ShaderPreprocessor.PrepareCompute(ComputeFillSource, "", _ => null, conventions), "device self-test fill"),
        new(ShaderPreprocessor.PrepareCompute(ComputeImageSource, "", _ => null, conventions), "device self-test image"),
        new(ShaderPreprocessor.PrepareCompute(ComputeProbeSource, "", _ => null, conventions), "device self-test probe"),
    ];

    /// <summary>The outcome.</summary>
    /// <param name="Passed">Whether every check passed.</param>
    /// <param name="Report">One line per check.</param>
    public readonly record struct Result(bool Passed, string Report);

    // M23b B5c part 2: the programs' v2 twins (shader interface v2) for a device that draws v2 programs in its own passes.
    // Push constants: words 0..1 the offset, word 2 coordMode / which, word 3 the texture's heap index, words 4..7 the
    // colour. In a v1 pass a v2 program's Y-down clip space lands on the rows a v1 program's GL clip space does.
    private const string VertexSource2 = """
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition + vec2(yetiPushF32(0), yetiPushF32(1)), 0.0, 1.0); }
        """;

    private const string FragmentSource2 = """
        out vec4 finalColor;
        void main() { finalColor = yetiPushVec4(4); }
        """;

    private const string SampleSource2 = """
        out vec4 finalColor;
        void main() { finalColor = yetiTexelFetch(yetiPushU32(3), ivec2(0), 0); }
        """;

    private const string TwoTargetsSource2 = """
        layout(location = 0) out vec4 first;
        layout(location = 1) out vec4 second;
        void main()
        {
            first = vec4(1.0, 0.0, 0.0, 1.0);
            second = vec4(0.0, 1.0, 0.0, 1.0);
        }
        """;

    private const string InputsVertexSource2 = """
        in vec2 vertexPosition;
        in vec4 vertexColor;
        in vec4 vertexTangent;
        out vec4 input0;
        void main()
        {
            input0 = yetiPushU32(2) == 0u ? vertexColor : vertexTangent;
            gl_Position = vec4(vertexPosition + vec2(yetiPushF32(0), yetiPushF32(1)), 0.0, 1.0);
        }
        """;

    private const string InputsFragmentSource2 = """
        in vec4 input0;
        out vec4 finalColor;
        void main() { finalColor = input0; }
        """;

    /// <summary>
    /// A self-test program: a v1 program (uniforms pushed, the texture on unit 0) or, on a device that draws v2 programs in
    /// its own passes, its v2 twin (the same values in push constants, the texture by heap index).
    /// </summary>
    private sealed class Program
    {
        private readonly IGpuDevice _device;
        private readonly IGpuDevice2? _device2;
        private readonly ShaderReflection? _reflection;

        private Program(IGpuDevice device, IGpuDevice2? device2, GpuShader shader, ShaderReflection? reflection)
        {
            (_device, _device2, Shader, _reflection) = (device, device2, shader, reflection);
        }

        /// <summary>The device program.</summary>
        public GpuShader Shader { get; }

        /// <summary>The v2 device when <paramref name="device"/> draws v2 programs in its own passes (the native device), else null.</summary>
        public static IGpuDevice2? V2Of(IGpuDevice device) =>
            device is IGpuDevice2 { Caps2.IsFull: true } d2 && device is ICommandListV2 { DrawsV2: true } ? d2 : null;

        /// <summary>Compiles the v1 program, or its v2 twin where the device draws v2 programs; null with the log on failure.</summary>
        public static Program? Create(IGpuDevice device, string vertex, string fragment, string vertex2, string fragment2, string name, out string log)
        {
            if (V2Of(device) is { } d2)
            {
                var v2 = d2.CreateShader2(new ShaderDesc2(vertex2, fragment2, name + " (v2)"));
                log = v2.Log;
                return v2.Ok ? new Program(device, d2, v2.Shader, null) : null;
            }
            var c = device.Conventions;
            var v1 = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(vertex, ShaderStage.Vertex, "", _ => null, c),
                ShaderPreprocessor.Prepare(fragment, ShaderStage.Fragment, "", _ => null, c), name));
            log = v1.Log;
            return v1.Ok ? new Program(device, null, v1.Shader, v1.Reflection) : null;
        }

        /// <summary>Its pipeline for <paramref name="desc"/> (whose shader is replaced with this program).</summary>
        public GpuPipeline Pipeline(PipelineDesc desc) =>
            _device2 != null ? _device2.GetPipeline2(desc with { Shader = Shader }) : _device.GetPipeline(desc with { Shader = Shader });

        /// <summary>Sets the next draw's values: the offset, the colour, the mode (coordMode or which) and the texture.</summary>
        public void Set(ICommandList cmd, Vector2 offset, Color color, int mode = 0, GpuTexture texture = default)
        {
            if (_device2 != null)
            {
                var list = (ICommandListV2)cmd;
                if (!texture.IsNull) list.UseHeap([HeapUse.Sampled(texture)]);
                Span<uint> words =
                [
                    BitConverter.SingleToUInt32Bits(offset.X), BitConverter.SingleToUInt32Bits(offset.Y), (uint)mode,
                    texture.IsNull ? 0 : _device2.HeapIndexOf(texture).Value,
                    BitConverter.SingleToUInt32Bits(color.R / 255f), BitConverter.SingleToUInt32Bits(color.G / 255f),
                    BitConverter.SingleToUInt32Bits(color.B / 255f), BitConverter.SingleToUInt32Bits(color.A / 255f),
                ];
                list.PushConstants(MemoryMarshal.AsBytes(words), 0);
                return;
            }
            if (!texture.IsNull) cmd.BindTextures([new TextureBinding(0, texture)]);
            Span<byte> block = stackalloc byte[Math.Max(16, _reflection!.BlockSize)];
            var w = new UniformWriter(Shader, _reflection, block);
            w.Set(_reflection.Find("offset"), offset);
            w.Set(_reflection.Find("color"), color);
            w.Set(_reflection.Find("coordMode"), mode);
            w.Set(_reflection.Find("which"), mode);
            cmd.PushUniforms(w.Done());
        }
    }

    /// <summary>
    /// Runs the test as frames of <paramref name="width"/>×<paramref name="height"/> (the window's size). With
    /// <paramref name="behindDevice"/> (the GL device's <c>SetUniformAsRaylib</c> during the transition), a second frame
    /// checks that a uniform changed behind the device's back is applied again when the device pushes it, and that
    /// <c>yetiFragCoord()</c> has its origin at the lower left.
    /// </summary>
    public static Result Run(IGpuDevice device, int width, int height, Action<GpuShader, string, Vector4>? behindDevice = null)
    {
        var report = new StringBuilder();
        var passed = true;
        void Check(bool ok, string what)
        {
            passed &= ok;
            report.Append(ok ? "  PASS " : "  FAIL ").AppendLine(what);
        }

        var v2 = Program.V2Of(device) != null;
        if (v2) report.AppendLine("  INFO the device draws v2 programs only (the native full tier): the programs are their v2 twins (M23b B5c part 2)");
        var program = Program.Create(device, VertexSource, FragmentSource, VertexSource2, FragmentSource2, "device self-test", out var shaderLog);
        Check(program != null, "shader compiles and links" + (program != null ? "" : ": " + shaderLog));
        if (program == null) return new Result(false, report.ToString());
        var shader = program.Shader;
        if (!v2)
        {
            var reflection = device.Reflect(shader);
            Check(reflection.Find("offset") >= 0 && reflection.Find("color") >= 0, "reflection finds the uniforms 'offset' and 'color'");
        }

        var target = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "self-test"));
        var layout = new VertexLayout(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));
        var pipeline = program.Pipeline(new PipelineDesc(shader, layout, Primitive.Triangles, BlendState.None, DepthState.None,
            CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        // The lower-left half of the target in NDC (x + y <= 0).
        ReadOnlySpan<Vector2> big = [new(-1, -1), new(1, -1), new(-1, 1)];
        var vertices = device.CreateBuffer(new BufferDesc(3 * 8, BufferUsage.Vertex, Name: "self-test vertices"));

        ImageData? image = null;
        var cmd = device.BeginFrame(Math.Max(1, width), Math.Max(1, height));
        if (cmd == null)
        {
            Check(false, "BeginFrame returned a command list");
            return new Result(false, report.ToString());
        }
        cmd.UpdateBuffer(vertices, 0, MemoryMarshal.AsBytes(big));
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 255, 255)), Name: "self-test"));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 3 * 8)]);
        program.Set(cmd, Vector2.Zero, new Color(255, 0, 0, 255));
        cmd.Draw(3);

        // A scissored clear inside the red half: pixels 8..15 turn green, their neighbours stay red.
        cmd.ClearRect(new RectI(8, 8, 8, 8), new Color(0, 255, 0, 255), null);

        // A small triangle near the top-left corner, from the transient ring, indexed; only the colour changes.
        var slice = cmd.Transient(3 * 8, BufferUsage.Vertex, out var data);
        MemoryMarshal.Cast<byte, Vector2>(data)[0] = new Vector2(-1, 0.5f);
        MemoryMarshal.Cast<byte, Vector2>(data)[1] = new Vector2(-0.5f, 0.5f);
        MemoryMarshal.Cast<byte, Vector2>(data)[2] = new Vector2(-1, 1);
        var indexSlice = cmd.Transient(3 * 2, BufferUsage.Index, out var indexData);
        MemoryMarshal.Cast<byte, ushort>(indexData)[0] = 0;
        MemoryMarshal.Cast<byte, ushort>(indexData)[1] = 1;
        MemoryMarshal.Cast<byte, ushort>(indexData)[2] = 2;
        cmd.BindVertexBuffers(0, [slice]);
        cmd.BindIndexBuffer(indexSlice, IndexFormat.UInt16);
        program.Set(cmd, Vector2.Zero, new Color(255, 255, 0, 255));
        cmd.DrawIndexed(3);
        cmd.EndRenderPass();
        cmd.Readback(target, i => image = i);
        device.EndFrame(cmd);

        Check(image != null, "the readback completed by EndFrame");
        if (image != null)
        {
            // GL window coordinates: readback row y is NDC row y from the bottom (no projection flip here).
            Expect(image, 4, 4, new Color(255, 0, 0, 255), "red triangle (draw from an uploaded buffer)");
            Expect(image, 20, 20, new Color(255, 0, 0, 255), "red outside the cleared rectangle (the clear is scissored)");
            Expect(image, 12, 12, new Color(0, 255, 0, 255), "green inside the cleared rectangle (ClearRect)");
            Expect(image, 2, 52, new Color(255, 255, 0, 255), "yellow (indexed transient draw, new uniform value, scissor off again)");
            Expect(image, 60, 60, new Color(0, 0, 255, 255), "blue clear colour (LoadOp.Clear)");
        }

        Compressed(device, layout, vertices, width, height, Check, Expect);
        UnfedInputs(device, width, height, Check, Expect);
        if (v2) Check(true, "compute: skipped here (v2 kernels dispatch in render graph passes: the render graph and bindless heap self-tests cover them)");
        else Compute(device, layout, vertices, width, height, Check, Expect);
        TwoTargets(device, layout, vertices, width, height, Check, Expect);

        if (behindDevice != null && !v2)
        {
            var reflection = device.Reflect(shader);
            Transition(device, behindDevice, shader, reflection, pipeline, vertices, target, width, height, reflection.Find("color"), reflection.Find("coordMode"), Check, Expect);
        }

        device.Destroy(vertices);
        device.Destroy(target);
        device.Destroy(shader);
        var after = device.BeginFrame(Math.Max(1, width), Math.Max(1, height));
        if (after != null) device.EndFrame(after);
        Check(true, "destroyed the buffer, texture and shader (freed at the end of the frame)");
        return new Result(passed, report.ToString());

        void Expect(ImageData img, int x, int y, Color want, string what)
        {
            var got = img.GetRgba8(x, y);
            Check(got == want, $"pixel ({x},{y}) {what}: {got}");
        }
    }

    /// <summary>
    /// M22 S4: a pass with two colour targets (the G-buffer passes' MRT): <c>ClearRect</c> clears the first to its colour
    /// and the second to transparent black (both as the pass's load operation and as a scissored clear quad), and one
    /// draw writes both outputs.
    /// </summary>
    private static void TwoTargets(IGpuDevice device, VertexLayout layout, GpuBuffer vertices, int width, int height,
        Action<bool, string> check, Action<ImageData, int, int, Color, string> expect)
    {
        var shader = Program.Create(device, VertexSource, TwoTargetsSource, VertexSource2, TwoTargetsSource2, "device self-test (two targets)", out var log);
        check(shader != null, "a program with two colour outputs compiles" + (shader != null ? "" : ": " + log));
        if (shader == null) return;
        var first = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "self-test first"));
        var second = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "self-test second"));
        var pipeline = shader.Pipeline(new PipelineDesc(shader.Shader, layout, Primitive.Triangles, BlendState.None, DepthState.None,
            CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8, TextureFormat.Rgba8)));
        ImageData? a = null, b = null;
        var cmd = device.BeginFrame(Math.Max(1, width), Math.Max(1, height));
        if (cmd != null)
        {
            cmd.BeginRenderPass(new RenderPassDesc(2, new ColorAttachment(first), default, new ColorAttachment(second), Name: "self-test two targets"));
            cmd.ClearRect(new RectI(0, 0, Size, Size), new Color(0, 0, 255, 255), null); // whole: the load operation
            cmd.BindPipeline(pipeline);
            cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 3 * 8)]);
            shader.Set(cmd, Vector2.Zero, default);
            cmd.Draw(3);
            cmd.ClearRect(new RectI(8, 8, 8, 8), new Color(0, 0, 255, 255), null); // scissored: the clear quad
            cmd.EndRenderPass();
            cmd.Readback(first, i => a = i);
            cmd.Readback(second, i => b = i);
            device.EndFrame(cmd);
        }
        check(a != null && b != null, "the two targets read back");
        if (a != null && b != null)
        {
            expect(a, 4, 4, new Color(255, 0, 0, 255), "first target: output 0 (red)");
            expect(b, 4, 4, new Color(0, 255, 0, 255), "second target: output 1 (green)");
            expect(a, 60, 60, new Color(0, 0, 255, 255), "first target: ClearRect's colour");
            expect(b, 60, 60, new Color(0, 0, 0, 0), "second target: ClearRect clears it to zero");
            expect(a, 12, 12, new Color(0, 0, 255, 255), "first target: the scissored clear's colour");
            expect(b, 12, 12, new Color(0, 0, 0, 0), "second target: the scissored clear's zero");
        }
        device.Destroy(first);
        device.Destroy(second);
        device.Destroy(shader.Shader);
    }

    /// <summary>
    /// One solid 4×4 block per block-compressed format (M21 CT1), with the colour it decodes to on any conforming GPU.
    /// The BC7 block is mode 6 with equal endpoints, P-bits 1 and every index 0.
    /// </summary>
    internal static (TextureFormat Format, byte[] Block, Color Color)[] CompressedBlocks()
    {
        var bc7 = new byte[16];
        var bit = 0;
        void Put(int value, int bits)
        {
            for (var i = 0; i < bits; i++, bit++)
                if (((value >> i) & 1) != 0) bc7[bit >> 3] |= (byte)(1 << (bit & 7));
        }
        Put(1 << 6, 7); // mode 6
        foreach (var component in (ReadOnlySpan<int>)[100, 50, 25, 127]) // R, G, B, A (7 bits): with P-bit 1, 201, 101, 51, 255
        {
            Put(component, 7);
            Put(component, 7);
        }
        Put(1, 1);
        Put(1, 1); // P-bits; the 63 index bits stay 0
        return
        [
            (TextureFormat.Bc4, [200, 200, 0, 0, 0, 0, 0, 0], new Color(200, 0, 0, 255)),
            (TextureFormat.Bc5, [200, 200, 0, 0, 0, 0, 0, 0, 100, 100, 0, 0, 0, 0, 0, 0], new Color(200, 100, 0, 255)),
            (TextureFormat.Bc1, [0x00, 0xF8, 0x00, 0xF8, 0, 0, 0, 0], new Color(255, 0, 0, 255)), // c0 == c1: index 0 is c0, opaque red
            (TextureFormat.Bc7, bc7, new Color(201, 101, 51, 255)),
        ];
    }

    /// <summary>
    /// Samples an 8×8 texture of each supported block-compressed format (four solid blocks, uploaded at load time) and
    /// checks the colour read back; unsupported formats are reported as skipped.
    /// </summary>
    private static void Compressed(IGpuDevice device, VertexLayout layout, GpuBuffer vertices, int width, int height,
        Action<bool, string> check, Action<ImageData, int, int, Color, string> expect)
    {
        var shader = Program.Create(device, VertexSource, SampleSource, VertexSource2, SampleSource2, "device self-test sampling", out var log);
        check(shader != null, "compressed: the sampling shader compiles" + (shader != null ? "" : ": " + log));
        if (shader == null) return;
        var pipeline = shader.Pipeline(new PipelineDesc(shader.Shader, layout, Primitive.Triangles, BlendState.None, DepthState.None,
            CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
        var cases = new List<(TextureFormat Format, Color Color, GpuTexture Texture, GpuTexture Target)>();
        foreach (var (format, block, color) in CompressedBlocks())
        {
            if (!device.SupportsFormat(format))
            {
                check(true, $"compressed: {format} not supported here (loaders decode it on the CPU)");
                continue;
            }
            var texture = device.CreateTexture(new TextureDesc(8, 8, format, Name: $"self-test {format}"));
            var blocks = new byte[block.Length * 4];
            for (var i = 0; i < 4; i++) block.CopyTo(blocks, i * block.Length);
            device.UploadTexture(texture, new TextureRegion(0, 0, 8, 8), blocks);
            var target = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: $"self-test {format} target"));
            cases.Add((format, color, texture, target));
        }
        if (cases.Count > 0)
        {
            var cmd = device.BeginFrame(Math.Max(1, width), Math.Max(1, height));
            if (cmd == null)
            {
                check(false, "BeginFrame returned a command list (compressed frame)");
                return;
            }
            var images = new ImageData?[cases.Count];
            for (var i = 0; i < cases.Count; i++)
            {
                var c = cases[i];
                cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(c.Target, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 0, 0)), Name: "self-test compressed"));
                cmd.BindPipeline(pipeline);
                cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 3 * 8)]);
                shader.Set(cmd, Vector2.Zero, default, texture: c.Texture);
                cmd.Draw(3);
                cmd.EndRenderPass();
            }
            for (var i = 0; i < cases.Count; i++)
            {
                var at = i;
                cmd.Readback(cases[i].Target, image => images[at] = image);
            }
            device.EndFrame(cmd);
            for (var i = 0; i < cases.Count; i++)
            {
                if (images[i] is { } image) expect(image, 0, 0, cases[i].Color, $"compressed: a {cases[i].Format} block samples as its colour");
                else check(false, $"compressed: the {cases[i].Format} readback completed");
            }
        }
        foreach (var c in cases)
        {
            device.Destroy(c.Texture);
            device.Destroy(c.Target);
        }
        device.Destroy(shader.Shader);
    }

    /// <summary>
    /// Shader inputs the layout doesn't feed read the defaults every device gives them: white for <c>vertexColor</c>
    /// (raylib's <c>DrawMesh</c> default: a mesh without colours isn't tinted) and (0,0,0,1) for any other input, also
    /// right after a draw that fed both from a buffer (GL leaves the current value undefined then; NVIDIA keeps the last
    /// vertex's). The GL device once left vertexColor at its current value, so the starter scene of <c>dotnet new
    /// yeti-3d</c>, with no 2D drawn after it, rendered black.
    /// </summary>
    private static void UnfedInputs(IGpuDevice device, int width, int height, Action<bool, string> check,
        Action<ImageData, int, int, Color, string> expect)
    {
        var shader = Program.Create(device, InputsVertexSource, InputsFragmentSource, InputsVertexSource2, InputsFragmentSource2, "device self-test inputs", out var log);
        check(shader != null, "unfed inputs: the shader compiles" + (shader != null ? "" : ": " + log));
        if (shader == null) return;
        // Fed: position, an RGBA8 colour and a float4 tangent, interleaved (28 bytes). Unfed: position only.
        var fedLayout = new VertexLayout(new VertexStream(28, false,
            new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2, 0),
            new VertexAttribute(AttributeLocations.Color, VertexFormat.UByte4Norm, 8),
            new VertexAttribute(AttributeLocations.Tangent, VertexFormat.Float4, 12)));
        var positionLayout = new VertexLayout(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));
        PipelineDesc Desc(VertexLayout layout) => new(shader.Shader, layout, Primitive.Triangles, BlendState.None, DepthState.None,
            CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8));
        var fed = shader.Pipeline(Desc(fedLayout));
        var unfed = shader.Pipeline(Desc(positionLayout));

        // One triangle in the lower-left quarter of NDC; the offset moves it to another quarter.
        ReadOnlySpan<Vector2> corner = [new(-1, -1), new(0, -1), new(-1, 0)];
        var fedData = new byte[3 * 28];
        for (var i = 0; i < 3; i++)
        {
            var v = fedData.AsSpan(i * 28);
            MemoryMarshal.Write(v, corner[i]);
            v[8] = 0;
            v[9] = 255;
            v[10] = 0;
            v[11] = 255; // green
            MemoryMarshal.Write(v[12..], new Vector4(0f, 0f, 1f, 1f)); // blue
        }
        var fedVertices = device.CreateBuffer(new BufferDesc(fedData.Length, BufferUsage.Vertex, Name: "self-test fed inputs"), fedData);
        var positions = device.CreateBuffer(new BufferDesc(3 * 8, BufferUsage.Vertex, Name: "self-test positions"), MemoryMarshal.AsBytes(corner));
        var target = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "self-test inputs"));

        var cmd = device.BeginFrame(Math.Max(1, width), Math.Max(1, height));
        if (cmd == null)
        {
            check(false, "BeginFrame returned a command list (inputs frame)");
            return;
        }
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear, StoreOp.Store, new Color(255, 0, 255, 255)), Name: "self-test inputs"));
        void Draw(ICommandList c, GpuPipeline pipeline, GpuBuffer buffer, int stride, Vector2 offset, int which)
        {
            c.BindPipeline(pipeline);
            c.BindVertexBuffers(0, [new BufferSlice(buffer, 0, 3 * stride)]);
            shader.Set(c, offset, default, which);
            c.Draw(3);
        }
        Draw(cmd, fed, fedVertices, 28, Vector2.Zero, 0);                // lower left: the fed colour, green
        Draw(cmd, unfed, positions, 8, new Vector2(1f, 0f), 0);         // lower right: unfed vertexColor
        Draw(cmd, fed, fedVertices, 28, new Vector2(1f, 1f), 1);        // upper right: the fed tangent, blue
        Draw(cmd, unfed, positions, 8, new Vector2(0f, 1f), 1);         // upper left: unfed vertexTangent
        cmd.EndRenderPass();
        ImageData? image = null;
        cmd.Readback(target, i => image = i);
        device.EndFrame(cmd);

        if (image == null) check(false, "unfed inputs: the readback completed");
        else
        {
            expect(image, 4, 4, new Color(0, 255, 0, 255), "unfed inputs: a fed vertexColor reads the buffer");
            expect(image, 36, 4, new Color(255, 255, 255, 255), "unfed inputs: an unfed vertexColor reads white");
            expect(image, 36, 36, new Color(0, 0, 255, 255), "unfed inputs: a fed vertexTangent reads the buffer");
            expect(image, 4, 36, new Color(0, 0, 0, 255), "unfed inputs: an unfed vertexTangent reads (0,0,0,1)");
        }
        device.Destroy(fedVertices);
        device.Destroy(positions);
        device.Destroy(target);
        device.Destroy(shader.Shader);
    }

    /// <summary>
    /// M22: two compute passes and an indirect draw (see the class remarks), checked by the drawn pixels and by reading
    /// the storage buffer back. Reported skipped without <see cref="GpuCaps.Compute"/>.
    /// </summary>
    private static void Compute(IGpuDevice device, VertexLayout layout, GpuBuffer vertices, int width, int height,
        Action<bool, string> check, Action<ImageData, int, int, Color, string> expect)
    {
        var caps = device.Caps;
        if (!caps.Compute || !caps.StorageBuffers || !caps.IndirectDraws || !caps.Textures3D)
        {
            check(true, "compute: skipped (no GpuCaps.Compute, StorageBuffers, IndirectDraws or Textures3D on this device)");
            return;
        }
        var conventions = device.Conventions;
        var programs = ComputePrograms(conventions);
        var fill = device.CreateComputeShader(programs[0]);
        var image = device.CreateComputeShader(programs[1]);
        var probe = device.CreateComputeShader(programs[2]);
        var draw = device.CreateShader(StorageProgram(conventions));
        check(fill.Ok && image.Ok && probe.Ok && draw.Ok, "compute: the compute shaders and the storage-reading program compile"
            + (fill.Ok ? "" : ": " + fill.Log) + (image.Ok ? "" : ": " + image.Log) + (probe.Ok ? "" : ": " + probe.Log) + (draw.Ok ? "" : ": " + draw.Log));
        if (!fill.Ok || !image.Ok || !probe.Ok || !draw.Ok) return;
        var fillReflection = fill.Reflection!;
        check(fillReflection.WorkgroupSize == (64, 1, 1) && image.Reflection!.WorkgroupSize == (4, 4, 1),
            $"compute: workgroup sizes reflect ({fillReflection.WorkgroupSize}, {image.Reflection!.WorkgroupSize})");

        const int count = 64;
        var values = device.CreateBuffer(new BufferDesc(count * 4, BufferUsage.Storage, Name: "self-test values"));
        var args = device.CreateBuffer(new BufferDesc(IndirectArgs.DrawBytes, BufferUsage.Storage | BufferUsage.Indirect, Name: "self-test args"));
        var storageImage = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.Storage, Name: "self-test image"));
        var volume = device.CreateTexture(new TextureDesc(2, 2, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.Storage, Name: "self-test volume", Depth: 2));
        var probed = device.CreateBuffer(new BufferDesc(16, BufferUsage.Storage, Name: "self-test probe"));
        var target = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "self-test compute"));
        var fillPipeline = device.GetComputePipeline(new ComputePipelineDesc(fill.Shader));
        var imagePipeline = device.GetComputePipeline(new ComputePipelineDesc(image.Shader));
        var probePipeline = device.GetComputePipeline(new ComputePipelineDesc(probe.Shader));
        var pipeline = device.GetPipeline(new PipelineDesc(draw.Shader, layout, Primitive.Triangles, BlendState.None, DepthState.None,
            CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));

        var cmd = device.BeginFrame(Math.Max(1, width), Math.Max(1, height));
        if (cmd == null)
        {
            check(false, "BeginFrame returned a command list (compute frame)");
            return;
        }
        cmd.BeginComputePass([StorageBinding.Of(0, values), StorageBinding.Of(1, args)], "self-test fill");
        cmd.BindComputePipeline(fillPipeline);
        Span<byte> block = stackalloc byte[Math.Max(16, fillReflection.BlockSize)];
        var uniforms = new UniformWriter(fill.Shader, fillReflection, block);
        uniforms.Set(fillReflection.Find("scale"), 3);
        uniforms.Set(fillReflection.Find("bias"), 7);
        cmd.PushUniforms(uniforms.Done());
        cmd.Dispatch(1);
        cmd.EndComputePass();
        cmd.BeginComputePass([StorageBinding.Of(0, storageImage), StorageBinding.Of(1, volume)], "self-test image");
        cmd.BindComputePipeline(imagePipeline);
        cmd.BindStorage([StorageBinding.Of(0, values)]);
        cmd.Dispatch(1, 1, 2);
        cmd.EndComputePass();
        cmd.BeginComputePass([StorageBinding.Of(0, probed)], "self-test probe");
        cmd.BindComputePipeline(probePipeline);
        cmd.BindStorage([StorageBinding.Of(0, storageImage), StorageBinding.Of(1, volume)]);
        cmd.Dispatch(1);
        cmd.EndComputePass();
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear, StoreOp.Store, new Color(0, 0, 0, 255)), Name: "self-test indirect"));
        cmd.BindPipeline(pipeline);
        cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 3 * 8)]);
        cmd.BindTextures([new TextureBinding(0, storageImage), new TextureBinding(draw.Reflection!.FindTexture("volume"), volume)]);
        cmd.BindStorage([StorageBinding.Of(0, values)]);
        cmd.DrawIndirect(new BufferSlice(args, 0, IndirectArgs.DrawBytes));
        cmd.EndRenderPass();
        ImageData? pixels = null;
        cmd.Readback(target, i => pixels = i);
        device.EndFrame(cmd);

        if (pixels == null) check(false, "compute: the readback completed");
        else
        {
            expect(pixels, 4, 4, new Color(220, 200, 153, 255),
                "compute: an indirect draw (arguments from compute) reads the storage buffer, the storage image and the 3D texture");
            expect(pixels, 60, 60, new Color(0, 0, 0, 255), "compute: outside the indirect triangle stays clear");
        }
        var read = device.ReadBufferForTests(values, 0, count * 4);
        var wrong = -1;
        for (var i = 0; i < count && wrong < 0; i++)
            if (MemoryMarshal.Read<uint>(read.AsSpan(i * 4)) != (uint)(i * 3 + 7)) wrong = i;
        check(wrong < 0, wrong < 0 ? "compute: the storage buffer reads back as values[i] = 3i + 7"
            : $"compute: values[{wrong}] read back as {MemoryMarshal.Read<uint>(read.AsSpan(wrong * 4))}, not {wrong * 3 + 7}");

        // 4×4 and 2×2×2 (imageSize), green 200 from values[1] = 10, blue 0.6 in slice 1 (imageLoad).
        var probes = device.ReadBufferForTests(probed, 0, 16);
        var got = new uint[4];
        for (var i = 0; i < 4; i++) got[i] = MemoryMarshal.Read<uint>(probes.AsSpan(i * 4));
        check(got is [44, 222, 200, 153], "compute: read-only storage textures read back their sizes and texels (44, 222, 200, 153): "
            + string.Join(", ", got));

        device.Destroy(values);
        device.Destroy(args);
        device.Destroy(probed);
        device.Destroy(storageImage);
        device.Destroy(volume);
        device.Destroy(target);
        device.Destroy(fill.Shader);
        device.Destroy(image.Shader);
        device.Destroy(probe.Shader);
        device.Destroy(draw.Shader);
    }

    private static void Transition(IGpuDevice device, Action<GpuShader, string, Vector4> behindDevice, GpuShader shader, ShaderReflection reflection,
        GpuPipeline pipeline, GpuBuffer vertices, GpuTexture target, int width, int height, int colorMember, int modeMember,
        Action<bool, string> check, Action<ImageData, int, int, Color, string> expect)
    {
        var cmd = device.BeginFrame(Math.Max(1, width), Math.Max(1, height));
        if (cmd == null)
        {
            check(false, "BeginFrame returned a command list (second frame)");
            return;
        }
        var green = new Color(0, 255, 0, 255);
        var block = new byte[reflection.BlockSize];
        void Draw(ICommandList c, int mode)
        {
            c.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Load, StoreOp.Store), Name: "self-test transition"));
            c.BindPipeline(pipeline);
            c.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 3 * 8)]);
            var w = new UniformWriter(shader, reflection, block);
            w.Set(colorMember, green);
            w.Set(modeMember, mode);
            c.PushUniforms(w.Done());
            c.Draw(3);
            c.EndRenderPass();
        }

        Draw(cmd, 0);                                          // the device applies green and trusts it
        behindDevice(shader, "color", new Vector4(0, 0, 1, 1)); // raylib overwrites it with blue
        Draw(cmd, 0);                                          // the same green again: must not be skipped
        ImageData? stale = null, coords = null;
        cmd.Readback(target, i => stale = i);
        Draw(cmd, 1);
        cmd.Readback(target, i => coords = i);
        device.EndFrame(cmd);
        if (stale == null || coords == null)
        {
            check(false, "the transition frame's readbacks completed");
            return;
        }
        expect(stale, 4, 4, green, "green again after raylib changed the uniform (no stale value trusted)");
        expect(coords, 2, 4, new Color(0, 0, 0, 255), "black below row 32 (yetiFragCoord: lower-left origin)");
        expect(coords, 2, 40, new Color(255, 0, 0, 255), "red from row 32 up (yetiFragCoord)");
    }
}
