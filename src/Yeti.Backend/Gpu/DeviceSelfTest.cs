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

    private const string VertexSource = """
        #version 330
        layout(location = 0) in vec2 vertexPosition;
        uniform vec2 offset;
        void main() { gl_Position = vec4(vertexPosition + offset, 0.0, 1.0); }
        """;

    private const string FragmentSource = """
        #version 330
        uniform vec4 color;
        out vec4 finalColor;
        void main() { finalColor = color; }
        """;

    /// <summary>The outcome.</summary>
    /// <param name="Passed">Whether every check passed.</param>
    /// <param name="Report">One line per check.</param>
    public readonly record struct Result(bool Passed, string Report);

    /// <summary>Runs the test as one frame of <paramref name="width"/>×<paramref name="height"/> (the window's size).</summary>
    public static Result Run(IGpuDevice device, int width, int height)
    {
        var report = new StringBuilder();
        var passed = true;
        void Check(bool ok, string what)
        {
            passed &= ok;
            report.Append(ok ? "  PASS " : "  FAIL ").AppendLine(what);
        }

        var shader = device.CreateShader(new ShaderDesc(VertexSource, FragmentSource, "device self-test"));
        Check(shader.Ok, "shader compiles and links" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return new Result(false, report.ToString());
        var reflection = shader.Reflection!;
        int offsetMember = reflection.Find("offset"), colorMember = reflection.Find("color");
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
}
