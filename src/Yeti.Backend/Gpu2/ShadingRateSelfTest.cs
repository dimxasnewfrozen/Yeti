using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Backend;

/// <summary>
/// Variable-rate shading on a real device (M23b B4, D-077), run after <see cref="RayQuerySelfTest"/> by the same switch
/// (<c>YETI_DEBUG_DEVICE_SELFTEST=1</c>, Sandbox3D's <c>--device-selftest</c>) on a device with
/// <see cref="GpuFeatures2.VariableRateShading"/>; skipped (passing) elsewhere. A full-screen v2 program colours each
/// fragment by its <c>gl_FragCoord</c>, so a coarse fragment shows as a block of equal pixels. Three 64×64 graph passes
/// with a depth attachment (as the engine's camera passes have: the native device attaches a shading-rate image only
/// there, see <c>VulkanGpuDevice.BeginRender</c>), read back:
/// <list type="number">
/// <item><b>image:</b> a shading-rate image (R8Uint, one texel per <see cref="GpuCaps2.ShadingRateTexelSize"/> tile) says
/// 2×2 on the left half and 1×1 on the right; the draw keeps the pass's default (1×1, MAX): every aligned 2×2 block on the
/// left is one colour, the right isn't;</item>
/// <item><b>draw rate:</b> no image; the draw sets 2×2 with KEEP: the whole target is 2×2 blocks;</item>
/// <item><b>full rate over an image:</b> the image of case 1, but the draw sets 1×1 with KEEP (what text and UI do): no
/// blocks anywhere.</item>
/// </list>
/// The image's layout and barrier come from the graph (<see cref="GraphPassBuilder.ShadingRate"/>).
/// </summary>
internal static class ShadingRateSelfTest
{
    private const int Size = 64;

    internal const string Vertex = """
        in vec2 vertexPosition;
        void main() { gl_Position = vec4(vertexPosition, 0.5, 1.0); }
        """;

    // A colour that changes from every pixel to the next in x and y (a coarse fragment repeats one).
    internal const string Fragment = """
        out vec4 finalColor;
        void main()
        {
            vec2 p = floor(gl_FragCoord.xy);
            finalColor = vec4(mod(p.x * 37.0 + p.y * 11.0, 251.0) / 255.0, mod(p.y * 53.0 + p.x * 5.0, 241.0) / 255.0, 0.5, 1.0);
        }
        """;

    private static readonly VertexLayout Positions = new(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));

    /// <summary>The outcome.</summary>
    /// <param name="Passed">Whether every check passed.</param>
    /// <param name="Report">One line per check.</param>
    public readonly record struct Result(bool Passed, string Report);

    /// <summary>How many aligned 2×2 blocks of <paramref name="image"/> in columns [<paramref name="x0"/>, <paramref name="x1"/>) are one colour, of how many.</summary>
    internal static (int Uniform, int Blocks) UniformBlocks(ImageData image, int x0, int x1)
    {
        int uniform = 0, blocks = 0;
        for (var y = 0; y + 1 < image.Height; y += 2)
            for (var x = x0; x + 1 < x1; x += 2)
            {
                var c = image.GetRgba8(x, y);
                blocks++;
                if (image.GetRgba8(x + 1, y) == c && image.GetRgba8(x, y + 1) == c && image.GetRgba8(x + 1, y + 1) == c) uniform++;
            }
        return (uniform, blocks);
    }

    /// <summary>Runs every case on <paramref name="device"/> as frames of <paramref name="width"/>×<paramref name="height"/>; it leaves no frame open.</summary>
    public static Result Execute(IGpuDevice2 device, int width, int height)
    {
        var report = new StringBuilder();
        var passed = true;
        void Check(bool ok, string what)
        {
            passed &= ok;
            report.Append(ok ? "  PASS " : "  FAIL ").AppendLine(what);
        }
        var caps = device.Caps2;
        if (!caps.Has(GpuFeatures2.VariableRateShading))
        {
            report.AppendLine("  PASS variable-rate shading: this device has none (skipped)");
            return new Result(true, report.ToString());
        }
        var texel = caps.ShadingRateTexelSize;
        Check(texel >= 8 && BitOperations.IsPow2(texel) && caps.ShadingRates.Contains(ShadingRate.Rate2x2),
            $"caps: {texel}-pixel tiles, rates {caps.ShadingRates}, MIN/MAX combiners {(caps.ShadingRateMinMax ? "yes" : "no")}");
        var v1 = device.V1;
        var shader = device.CreateShader2(new ShaderDesc2(Vertex, Fragment, "shading rate self-test"));
        Check(shader.Ok, "the v2 program compiles" + (shader.Ok ? "" : ": " + shader.Log));
        if (!shader.Ok) return new Result(false, report.ToString());
        var pipeline = device.GetPipeline2(new PipelineDesc(shader.Shader, Positions, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
            ColorMask.All, new TargetFormats(TextureFormat.Rgba8, Depth: TextureFormat.Depth24)));
        ReadOnlySpan<Vector2> full = [new(-1, -1), new(3, -1), new(-1, 3)];
        var triangle = v1.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex, Name: "shading rate self-test triangle"), MemoryMarshal.AsBytes(full));
        var tiles = (Size + texel - 1) / texel;
        var rates = v1.CreateTexture(new TextureDesc(tiles, tiles, TextureFormat.R8Uint, TextureUsage.Storage | TextureUsage.ShadingRate, Name: "shading rate self-test image"));
        var texels = new byte[tiles * tiles];
        for (var y = 0; y < tiles; y++)
            for (var x = 0; x < tiles; x++) texels[y * tiles + x] = (byte)(x * texel < Size / 2 ? ShadingRate.Rate2x2 : ShadingRate.Rate1x1);
        v1.UploadTexture(rates, new TextureRegion(0, 0, tiles, tiles), texels);
        var target = v1.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "shading rate self-test target"));
        try
        {
            var image = Frame(device, width, height, pipeline, triangle, target, rates, null, Check, "image");
            if (image != null)
            {
                var (leftUniform, leftBlocks) = UniformBlocks(image, 0, Size / 2);
                var (rightUniform, rightBlocks) = UniformBlocks(image, Size / 2, Size);
                Check(leftUniform == leftBlocks && rightUniform == 0,
                    $"image: 2×2 tiles on the left shade one fragment per 2×2 pixels ({leftUniform}/{leftBlocks} uniform blocks), 1×1 on the right every pixel ({rightUniform}/{rightBlocks})");
            }
            image = Frame(device, width, height, pipeline, triangle, target, default, (ShadingRate.Rate2x2, ShadingRateCombiner.Keep), Check, "draw rate");
            if (image != null)
            {
                var (uniform, blocks) = UniformBlocks(image, 0, Size);
                Check(uniform == blocks, $"draw rate: a draw at 2×2 (KEEP) in a pass without an image is 2×2 blocks everywhere ({uniform}/{blocks})");
            }
            image = Frame(device, width, height, pipeline, triangle, target, rates, (ShadingRate.Rate1x1, ShadingRateCombiner.Keep), Check, "full rate");
            if (image != null)
            {
                var (uniform, blocks) = UniformBlocks(image, 0, Size);
                Check(uniform == 0, $"full rate: a draw at 1×1 (KEEP) over the image shades every pixel ({uniform}/{blocks} uniform blocks)");
            }
        }
        finally
        {
            v1.Destroy(target);
            v1.Destroy(rates);
            v1.Destroy(triangle);
            v1.Destroy(shader.Shader);
        }
        return new Result(passed, report.ToString());
    }

    private static ImageData? Frame(IGpuDevice2 device, int width, int height, GpuPipeline pipeline, GpuBuffer triangle, GpuTexture target, GpuTexture rates,
        (ShadingRate Rate, ShadingRateCombiner Combiner)? drawRate, Action<bool, string> check, string what)
    {
        var v1 = device.V1;
        var graph = new RenderGraph();
        var output = graph.Import(target, v1.Describe(target), "target");
        var pass = graph.AddRenderPass("shading rate " + what, (ctx, _) =>
        {
            var e = ctx.Encoder;
            if (drawRate is { } r) e.SetShadingRate(r.Rate, r.Combiner);
            e.BindPipeline(pipeline);
            e.BindVertexBuffers(0, [new BufferSlice(triangle, 0, 24)]);
            e.Draw(3);
        }).Color(output, LoadOp.Clear, StoreOp.Store, default)
            .Depth(graph.CreateTexture(new TextureDesc(Size, Size, TextureFormat.Depth24, TextureUsage.RenderTarget, Name: "shading rate self-test depth")), LoadOp.Clear, StoreOp.DontCare, 0f);
        if (!rates.IsNull) pass.ShadingRate(graph.Import(rates, v1.Describe(rates), "rates"));
        if (!graph.Compile(device.Caps2))
        {
            check(false, $"{what}: the graph compiles: " + string.Join("; ", graph.Errors));
            return null;
        }
        var cmd = v1.BeginFrame(Math.Max(1, width), Math.Max(1, height));
        if (cmd == null)
        {
            check(false, $"{what}: BeginFrame returned a command list");
            return null;
        }
        ImageData? image = null;
        graph.Execute(device);
        cmd.Readback(target, i => image = i);
        v1.EndFrame(cmd);
        if (graph.Errors.Count > 0) check(false, $"{what}: the graph ran clean: " + string.Join("; ", graph.Errors));
        if (image == null) check(false, $"{what}: the target was read back");
        graph.ReleasePool(v1);
        return image;
    }
}
