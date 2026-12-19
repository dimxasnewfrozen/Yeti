using System.Numerics;
using Raylib_cs;
using Yeti.Backend;
using Yeti.Backend.Raylib;
using RlColor = Raylib_cs.Color;

namespace Yeti.Graphics;

/// <summary>
/// The device self-test's 2D check (M19 S6, transitional until S11): draws the same shapes, textured quads and text once
/// with raylib's immediate mode and once with <see cref="Batch2D"/> on the GL device, into two off-screen targets, reads
/// both back and compares them byte for byte. Run by <c>YETI_DEBUG_DEVICE_SELFTEST=1</c> (Sandbox3D
/// <c>--device-selftest</c>) after the device checks.
/// </summary>
internal static class Batch2DSelfTest
{
    private const int Size = 128;

    /// <summary>Runs the comparison; appends one PASS/FAIL line to <paramref name="report"/> and returns whether it passed.</summary>
    public static bool Run(GlDevice device, Fonts fonts, System.Text.StringBuilder report)
    {
        var sampler = new SamplerDesc(Filter.Nearest, Filter.Nearest, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp);
        var raylibTarget = GpuInterop.CreateRenderTexture(Size, Size, TextureFormat.Rgba8, TextureFormat.Depth24, sampler, name: "selftest raylib 2d");
        var batchTarget = GpuInterop.CreateRenderTexture(Size, Size, TextureFormat.Rgba8, TextureFormat.Depth24, sampler, name: "selftest batch 2d");
        ImageData? expected = null, actual = null;
        string? failure = null;
        try
        {
            if (!GpuInterop.TryGetRenderTexture(raylibTarget, out var raylibColor, out _)
                || !GpuInterop.TryGetRenderTexture(batchTarget, out var batchColor, out var batchDepth))
                failure = "the targets could not be made";
            else
            {
                var cmd = device.BeginFrame(Size, Size) ?? throw new InvalidOperationException("No frame.");
                var font = Raylib.GetFontDefault();
                var glyphs = fonts.DefaultGlyphs();

                // raylib, as the engine drew before S6 (BeginTextureMode: its own ortho, culling on).
                Raylib.BeginTextureMode(raylibTarget);
                Raylib.ClearBackground(new RlColor(20, 30, 40, 255));
                Raylib.DrawRectangle(4, 4, 50, 20, new RlColor(200, 40, 40, 255));
                Raylib.DrawRectanglePro(new Rectangle(64, 40, 30, 12), new Vector2(15, 6), 33f, new RlColor(40, 200, 60, 180));
                Raylib.DrawCircleV(new Vector2(30, 70), 17.5f, new RlColor(250, 220, 30, 200));
                Raylib.DrawRing(new Vector2(90, 90), 10, 20, 0, 360, 48, new RlColor(30, 120, 250, 255));
                Raylib.DrawLineEx(new Vector2(2, 120), new Vector2(126, 100), 3, new RlColor(255, 255, 255, 140));
                Raylib.DrawCircleLinesV(new Vector2(100, 30), 12, RlColor.Magenta);
                Raylib.DrawTextEx(font, "Yeti 2D!\nq?", new Vector2(6, 30), 20, 2, RlColor.White);
                Raylib.DrawTextPro(font, "rot", new Vector2(70, 60), new Vector2(5, 5), -20f, 10, 1, RlColor.SkyBlue);
                Raylib.DrawTexturePro(font.Texture, new Rectangle(0, 0, -64, 64), new Rectangle(60, 64, 32, 32), new Vector2(16, 16), 45f, RlColor.Orange);
                Raylib.EndTextureMode();
                Raylib.BeginTextureMode(batchTarget);
                Raylib.ClearBackground(new RlColor(20, 30, 40, 255));
                Raylib.EndTextureMode();

                // The same through Batch2D on the device.
                var batch = new Batch2D(device);
                var projection = RlMath.Multiply(RlMatrix.Identity, RlMath.Ortho(0, Size, Size, 0, 0.0f, 1.0f));
                batch.Begin(new Batch2DTarget(new RenderPassDesc(1, new ColorAttachment(batchColor), new DepthAttachment(batchDepth)),
                    new RectI(0, 0, Size, Size), projection, RlMatrix.Identity, CullMode.Back, DepthState.None));
                Shapes2D.Rectangle(batch, 4, 4, 50, 20, new Color(200, 40, 40, 255));
                Shapes2D.RectanglePro(batch, new Rect(64, 40, 30, 12), new Vector2(15, 6), 33f, new Color(40, 200, 60, 180));
                Shapes2D.CircleV(batch, new Vector2(30, 70), 17.5f, new Color(250, 220, 30, 200));
                Shapes2D.Ring(batch, new Vector2(90, 90), 10, 20, 0, 360, 48, new Color(30, 120, 250, 255));
                Shapes2D.LineEx(batch, new Vector2(2, 120), new Vector2(126, 100), 3, new Color(255, 255, 255, 140));
                Shapes2D.CircleLinesV(batch, new Vector2(100, 30), 12, new Color(255, 0, 255, 255));
                TextRenderer.Draw(batch, glyphs, "Yeti 2D!\nq?", new Vector2(6, 30), 20, 2, Color.White);
                TextRenderer.DrawPro(batch, glyphs, "rot", new Vector2(70, 60), new Vector2(5, 5), -20f, 10, 1, new Color(102, 191, 255, 255));
                Shapes2D.TexturePro(batch, glyphs.Texture, new Rect(0, 0, -64, 64), new Rect(60, 64, 32, 32), new Vector2(16, 16), 45f, new Color(255, 161, 0, 255));
                batch.End();

                cmd.Readback(raylibColor, image => expected = image);
                cmd.Readback(batchColor, image => actual = image);
                device.EndFrame(cmd);
            }
        }
        finally
        {
            GpuInterop.DestroyRenderTexture(raylibTarget);
            GpuInterop.DestroyRenderTexture(batchTarget);
        }

        if (failure == null)
        {
            if (expected == null || actual == null) failure = "a readback did not complete";
            else
            {
                var differ = 0;
                for (var i = 0; i < expected.Pixels.Length; i += 4)
                    if (!expected.Pixels.AsSpan(i, 4).SequenceEqual(actual.Pixels.AsSpan(i, 4))) differ++;
                var drawn = 0;
                for (var i = 0; i < expected.Pixels.Length; i += 4)
                    if (expected.Pixels[i] != 20 || expected.Pixels[i + 1] != 30 || expected.Pixels[i + 2] != 40) drawn++;
                if (differ > 0) failure = $"{differ} of {Size * Size} pixels differ from raylib's";
                else if (drawn < 1000) failure = $"only {drawn} pixels drawn";
            }
        }
        report.Append(failure == null ? "  PASS " : "  FAIL ").Append("Batch2D draws shapes, textures and text exactly as raylib does")
            .Append(failure == null ? "" : ": " + failure).Append('\n');
        return failure == null;
    }
}
