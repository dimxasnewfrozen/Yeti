using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Backend;

/// <summary>
/// A smoke test for a real device (the debug switch <c>YETI_DEBUG_DEVICE_SELFTEST=1</c>, or Sandbox3D's hidden
/// <c>--device-selftest</c> flag): renders into a 64×64 off-screen target and reads it back. It covers buffer creation
/// and upload, a shader with uniforms pushed per draw, a pipeline, a cleared pass, a scissored <c>ClearRect</c>, an
/// indexed draw from the transient ring, readback, and deferred destruction. Needs a GPU: on the
/// <see cref="RecordingDevice"/> the pixels are zeros and it fails.
/// </summary>
internal static class DeviceSelfTest
{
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

    /// <summary>The outcome.</summary>
    /// <param name="Passed">Whether every check passed.</param>
    /// <param name="Report">One line per check.</param>
    public readonly record struct Result(bool Passed, string Report);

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

        var conventions = device.Conventions;
        var shader = device.CreateShader(new ShaderDesc(
            ShaderPreprocessor.Prepare(VertexSource, ShaderStage.Vertex, "", _ => null, conventions),
            ShaderPreprocessor.Prepare(FragmentSource, ShaderStage.Fragment, "", _ => null, conventions), "device self-test"));
        Check(shader.Ok, "shader compiles and links" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return new Result(false, report.ToString());
        var reflection = shader.Reflection!;
        int offsetMember = reflection.Find("offset"), colorMember = reflection.Find("color"), modeMember = reflection.Find("coordMode");
        Check(offsetMember >= 0 && colorMember >= 0, "reflection finds the uniforms 'offset' and 'color'");

        var target = device.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "self-test"));
        var layout = new VertexLayout(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));
        var pipeline = device.GetPipeline(new PipelineDesc(shader.Shader, layout, Primitive.Triangles, BlendState.None, DepthState.None,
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
        Span<byte> block = stackalloc byte[reflection.BlockSize];
        var uniforms = new UniformWriter(shader.Shader, reflection, block);
        uniforms.Set(offsetMember, Vector2.Zero);
        uniforms.Set(colorMember, new Color(255, 0, 0, 255));
        cmd.PushUniforms(uniforms.Done());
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
        uniforms = new UniformWriter(shader.Shader, reflection, block);
        uniforms.Set(colorMember, new Color(255, 255, 0, 255));
        cmd.PushUniforms(uniforms.Done());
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

        if (behindDevice != null) Transition(device, behindDevice, shader.Shader, reflection, pipeline, vertices, target, width, height, colorMember, modeMember, Check, Expect);

        device.Destroy(vertices);
        device.Destroy(target);
        device.Destroy(shader.Shader);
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
        var conventions = device.Conventions;
        var shader = device.CreateShader(new ShaderDesc(
            ShaderPreprocessor.Prepare(VertexSource, ShaderStage.Vertex, "", _ => null, conventions),
            ShaderPreprocessor.Prepare(SampleSource, ShaderStage.Fragment, "", _ => null, conventions), "device self-test sampling"));
        check(shader.Ok, "compressed: the sampling shader compiles" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return;
        var pipeline = device.GetPipeline(new PipelineDesc(shader.Shader, layout, Primitive.Triangles, BlendState.None, DepthState.None,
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
                cmd.BindTextures([new TextureBinding(0, c.Texture)]);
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
        var conventions = device.Conventions;
        var shader = device.CreateShader(new ShaderDesc(
            ShaderPreprocessor.Prepare(InputsVertexSource, ShaderStage.Vertex, "", _ => null, conventions),
            ShaderPreprocessor.Prepare(InputsFragmentSource, ShaderStage.Fragment, "", _ => null, conventions), "device self-test inputs"));
        check(shader.Ok, "unfed inputs: the shader compiles" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return;
        var reflection = shader.Reflection!;
        int offsetMember = reflection.Find("offset"), whichMember = reflection.Find("which");
        // Fed: position, an RGBA8 colour and a float4 tangent, interleaved (28 bytes). Unfed: position only.
        var fedLayout = new VertexLayout(new VertexStream(28, false,
            new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2, 0),
            new VertexAttribute(AttributeLocations.Color, VertexFormat.UByte4Norm, 8),
            new VertexAttribute(AttributeLocations.Tangent, VertexFormat.Float4, 12)));
        var positionLayout = new VertexLayout(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));
        PipelineDesc Desc(VertexLayout layout) => new(shader.Shader, layout, Primitive.Triangles, BlendState.None, DepthState.None,
            CullMode.None, true, ColorMask.All, new TargetFormats(TextureFormat.Rgba8));
        var fed = device.GetPipeline(Desc(fedLayout));
        var unfed = device.GetPipeline(Desc(positionLayout));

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
        Span<byte> block = stackalloc byte[reflection.BlockSize];
        cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Clear, StoreOp.Store, new Color(255, 0, 255, 255)), Name: "self-test inputs"));
        void Draw(ICommandList c, GpuPipeline pipeline, GpuBuffer buffer, int stride, Vector2 offset, int which, Span<byte> uniformBlock)
        {
            c.BindPipeline(pipeline);
            c.BindVertexBuffers(0, [new BufferSlice(buffer, 0, 3 * stride)]);
            var w = new UniformWriter(shader.Shader, reflection, uniformBlock);
            w.Set(offsetMember, offset);
            w.Set(whichMember, which);
            c.PushUniforms(w.Done());
            c.Draw(3);
        }
        Draw(cmd, fed, fedVertices, 28, Vector2.Zero, 0, block);                // lower left: the fed colour, green
        Draw(cmd, unfed, positions, 8, new Vector2(1f, 0f), 0, block);         // lower right: unfed vertexColor
        Draw(cmd, fed, fedVertices, 28, new Vector2(1f, 1f), 1, block);        // upper right: the fed tangent, blue
        Draw(cmd, unfed, positions, 8, new Vector2(0f, 1f), 1, block);         // upper left: unfed vertexTangent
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
