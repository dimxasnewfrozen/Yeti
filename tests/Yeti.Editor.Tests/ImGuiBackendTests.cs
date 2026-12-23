using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;
using Yeti.Backend;
using Yeti.Input;

namespace Yeti.Editor.Tests;

/// <summary>
/// The editor's own ImGui backend: the renderer's translation of draw lists into device commands on the
/// recording device, and the platform's key mapping and input events.
/// </summary>
[Collection("imgui")] // one ImGui context at a time
public class ImGuiBackendTests
{
    // ---------------------------------------------------------------- renderer

    [Fact]
    public void ScissorScalesClipRectanglesByTheFramebufferScaleInGlWindowCoordinates()
    {
        // rlImGui's arithmetic: x and width scaled, y from the bottom of the display, truncated where it truncated.
        var scissor = ImGuiRenderer.Scissor(new Vector4(10, 20, 110, 70), Vector2.Zero, new Vector2(400, 300), new Vector2(2, 2));
        Assert.Equal(new RectI(20, 460, 200, 100), scissor);
        Assert.Equal(new RectI(10, 230, 100, 50), ImGuiRenderer.Scissor(new Vector4(10, 20, 110, 70), Vector2.Zero, new Vector2(400, 300), Vector2.One));
        // Fractional rectangles truncate like rlImGui did (the bottom edge is truncated before the flip).
        Assert.Equal(new RectI(15, 345, 151, 75), ImGuiRenderer.Scissor(new Vector4(10.5f, 20.5f, 111.25f, 70.9f), Vector2.Zero, new Vector2(400, 300), new Vector2(1.5f, 1.5f)));
        // The display position is subtracted first.
        Assert.Equal(new RectI(10, 230, 100, 50), ImGuiRenderer.Scissor(new Vector4(110, 120, 210, 170), new Vector2(100, 100), new Vector2(400, 300), Vector2.One));
    }

    [Fact]
    public void ProjectionMapsTheDisplayToClipSpaceLikeRaylibsOrtho()
    {
        // The matrix is in GL's layout (column vectors): transpose for System.Numerics' row-vector transform.
        var p = Matrix4x4.Transpose(ImGuiRenderer.Projection(Vector2.Zero, new Vector2(1280, 720)));
        var topLeft = Vector4.Transform(new Vector4(0, 0, 0, 1), p);
        var bottomRight = Vector4.Transform(new Vector4(1280, 720, 0, 1), p);
        Assert.Equal(new Vector4(-1, 1, 0, 1), topLeft);
        Assert.Equal(new Vector4(1, -1, 0, 1), bottomRight);
    }

    [Fact]
    public void OnAWindowDrawnFlippedTheProjectionAndScissorsCountRowsFromTheTop()
    {
        // The native backend draws the window like an off-screen target (row 0 at the top).
        var p = Matrix4x4.Transpose(ImGuiRenderer.Projection(Vector2.Zero, new Vector2(1280, 720), flipY: true));
        Assert.Equal(new Vector4(-1, -1, 0, 1), Vector4.Transform(new Vector4(0, 0, 0, 1), p));
        Assert.Equal(new Vector4(1, 1, 0, 1), Vector4.Transform(new Vector4(1280, 720, 0, 1), p));

        var device = new RecordingDevice { Conventions = GpuConventions.Native };
        using var renderer = new ImGuiRenderer(device);
        var atlas = ImGuiRenderer.TextureOf(renderer.SetFontAtlas(4, 2, new byte[4 * 2 * 4]));
        var data = new FakeDrawData(new Vector2(400, 300), new Vector2(2, 2),
            new FakeList(4, [0, 1, 2], new ImGuiDrawCommand(new Vector4(10, 20, 110, 70), ImGuiRenderer.TextureId(atlas), 0, 0, 3)));
        var cmd = device.BeginFrame(800, 600)!;
        var pass = RenderPassDesc.Swapchain();
        cmd.BeginRenderPass(pass);
        renderer.Render(data, cmd, pass, new RectI(0, 0, 800, 600));
        cmd.EndRenderPass();
        device.EndFrame(cmd);

        var scissors = device.Commands.Where(c => c.Kind == RecordedKind.Scissor && c.Size != 0).Select(c => c.Rect).ToList();
        Assert.Equal([new RectI(20, 40, 200, 100)], scissors); // GL's rows 460..560 from the bottom are rows 40..140 from the top
    }

    [Fact]
    public void DrawListsBecomeOneTransientUploadAndIndexedDrawsWithOffsetsScissorsAndTextureSwitches()
    {
        var device = new RecordingDevice();
        using var renderer = new ImGuiRenderer(device);
        var atlas = ImGuiRenderer.TextureOf(renderer.SetFontAtlas(4, 2, new byte[4 * 2 * 4])); // load time: outside a frame
        var other = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Rgba8));
        var clip = new Vector4(10, 20, 110, 70);
        var full = new Vector4(0, 0, 400, 300);
        var data = new FakeDrawData(new Vector2(400, 300), new Vector2(2, 2),
            new FakeList(4, [0, 1, 2, 0, 2, 3],
                new ImGuiDrawCommand(clip, ImGuiRenderer.TextureId(atlas), 0, 0, 3),
                new ImGuiDrawCommand(clip, ImGuiRenderer.TextureId(atlas), 0, 3, 3)), // same scissor and texture: no rebinding
            new FakeList(5, [0, 1, 2, 2, 3, 4, 0, 1, 2],
                new ImGuiDrawCommand(full, 0, 0, 0, 3),                               // 0: the white texture
                new ImGuiDrawCommand(new Vector4(50, 50, 50, 80), 0, 0, 3, 3),         // empty clip: skipped
                new ImGuiDrawCommand(full, 12345, 0, 3, 3, Callback: true),            // a user callback: skipped
                new ImGuiDrawCommand(full, ImGuiRenderer.TextureId(other), 2, 6, 3))); // VtxOffset 2

        var cmd = device.BeginFrame(800, 600)!;
        var pass = RenderPassDesc.Swapchain();
        cmd.BeginRenderPass(pass);
        renderer.Render(data, cmd, pass, new RectI(0, 0, 800, 600));
        cmd.EndRenderPass();
        device.EndFrame(cmd);

        Assert.Empty(device.Validate());
        var frame = device.Commands.SkipWhile(c => c.Kind != RecordedKind.BeginFrame).ToList();

        // One vertex slice (9 vertices) and one index slice (15 indices), filled list after list.
        var transients = frame.Where(c => c.Kind == RecordedKind.Transient).ToList();
        Assert.Equal(2, transients.Count);
        Assert.Equal(9 * ImGuiRenderer.VertexSize, transients[0].Size);
        Assert.Equal(15 * sizeof(ushort), transients[1].Size);
        var ring = device.Ring.Chunk(0);
        var vertices = MemoryMarshal.Cast<byte, float>(ring.AsSpan(transients[0].Offset, transients[0].Size));
        Assert.Equal(1004f, vertices[5 * 4]); // list 1's first vertex follows list 0's four (x = 1000 + list * 4 + i)
        var indices = MemoryMarshal.Cast<byte, ushort>(ring.AsSpan(transients[1].Offset, transients[1].Size)).ToArray();
        Assert.Equal(new ushort[] { 0, 1, 2, 0, 2, 3, 0, 1, 2, 2, 3, 4, 0, 1, 2 }, indices);

        var bound = frame.Single(c => c.Kind == RecordedKind.BindIndexBuffer);
        Assert.Equal(IndexFormat.UInt16, bound.IndexFormat);
        var pipeline = device.Describe(new GpuPipeline(frame.Single(c => c.Kind == RecordedKind.BindPipeline).Handle));
        Assert.Equal(BlendState.Alpha, pipeline.Blend);
        Assert.Equal(DepthState.None, pipeline.Depth);
        Assert.Equal(CullMode.None, pipeline.Cull);
        Assert.Same(ImGuiRenderer.Layout, pipeline.Layout);

        // Draws: (count, first index, base vertex) with each list's offsets added.
        var draws = frame.Where(c => c.Kind == RecordedKind.DrawIndexed).Select(c => (c.Counts.Count, c.Counts.First, c.Counts.BaseVertex)).ToList();
        Assert.Equal([(3, 0, 0), (3, 3, 0), (3, 6, 4), (3, 12, 6)], draws);

        // Scissors: the clip rectangle scaled by 2, the full display, then none at the end.
        var scissors = frame.Where(c => c.Kind == RecordedKind.Scissor).Select(c => c.Size == 0 ? (RectI?)null : c.Rect).ToList();
        Assert.Equal([new RectI(20, 460, 200, 100), new RectI(0, 0, 800, 600), null], scissors);

        // Textures: bound only when they change (atlas, white, the other texture).
        var textures = frame.Where(c => c.Kind == RecordedKind.BindTextures).Select(c => c.Textures.Single()).ToList();
        Assert.Equal([atlas, device.White, other], textures.Select(t => t.Texture));
        Assert.All(textures, t => Assert.Equal(TextureUnits.Albedo, t.Unit));
        Assert.Equal(4, renderer.DrawCalls);
    }

    [Fact]
    public void FontAtlasRebuiltInsideAFrameUploadsThroughTheCommandListAndReplacesTheOldTexture()
    {
        var device = new RecordingDevice();
        using var renderer = new ImGuiRenderer(device);
        var first = ImGuiRenderer.TextureOf(renderer.SetFontAtlas(2, 2, new byte[16]));
        var cmd = device.BeginFrame(64, 64)!;
        var second = ImGuiRenderer.TextureOf(renderer.SetFontAtlas(4, 4, new byte[64]));
        device.EndFrame(cmd);

        Assert.Empty(device.Validate());
        Assert.NotEqual(first, second);
        Assert.False(device.IsValid(first));
        Assert.Equal(second, renderer.FontAtlas);
        Assert.Contains(device.Commands, c => c.Kind == RecordedKind.UploadTexture && c.Handle == first.Value);
        Assert.Contains(device.Commands, c => c.Kind == RecordedKind.UpdateTexture && c.Handle == second.Value);
        Assert.Equal(new SamplerDesc(Filter.Nearest, Filter.Nearest), device.TextureSampler(second));
    }

    [Fact]
    public void NothingIsDrawnForEmptyDrawData()
    {
        var device = new RecordingDevice();
        using var renderer = new ImGuiRenderer(device);
        var cmd = device.BeginFrame(64, 64)!;
        var pass = RenderPassDesc.Swapchain();
        cmd.BeginRenderPass(pass);
        renderer.Render(new FakeDrawData(new Vector2(64, 64), Vector2.One), cmd, pass, new RectI(0, 0, 64, 64));
        cmd.EndRenderPass();
        device.EndFrame(cmd);
        Assert.DoesNotContain(device.Commands, c => c.Kind is RecordedKind.Transient or RecordedKind.DrawIndexed);
    }

    [Fact]
    public void TheTextFontCoversWhatImGuisOwnFontDidAndEveryIcon()
    {
        Assert.Equal(394668, UiScaling.FontFile(UiScaling.IconFontResource).Length); // Font Awesome 6.4.2 Free Solid, as rlImGui-cs 3.2.0 embedded it
        var context = ImGui.CreateContext();
        try
        {
            UiScaling.Setup(null); // no GPU: the atlas is built, not uploaded
            for (var c = 0x20; c <= 0xff; c++)
                if (c is < 0x7f or (> 0x9f and not 0xad) && UiScaling.HasGlyph(UiScaling.Code, (ushort)c))
                {
                    Assert.True(UiScaling.HasGlyph((ushort)c), $"U+{c:X4} in the text font");
                    Assert.True(UiScaling.HasGlyph(UiScaling.Bold, (ushort)c), $"U+{c:X4} in the SemiBold");
                }
            foreach (var field in typeof(Icons).GetFields())
                foreach (var icon in (string)field.GetValue(null)!)
                    Assert.True(UiScaling.HasGlyph(icon), $"Icons.{field.Name}");
            foreach (var icon in Icons.Large) Assert.True(UiScaling.HasGlyph(UiScaling.Title, icon));
            Assert.True(UiScaling.HasGlyph('…'));
        }
        finally
        {
            UiScaling.Shutdown();
            ImGui.DestroyContext(context);
        }
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void TextIsRasterizedAtWholePixelsForTheScaleAndDigitsShareAWidth(float scale)
    {
        var context = ImGui.CreateContext();
        try
        {
            EditorTheme.Apply(dark: true);
            UiScaling.Setup(null);
            UiScaling.CaptureBaseStyle();
            UiScaling.Apply(2.75f); // another size first: applying a scale doesn't build on the last one
            UiScaling.Apply(scale);
            var regular = ImGui.GetIO().Fonts.Fonts[0];
            Assert.Equal(MathF.Round(EditorTheme.Current.TextSize * scale), regular.FontSize);
            Assert.Equal(MathF.Truncate(7 * scale), ImGui.GetStyle().FramePadding.X);
            Assert.Equal(EditorTheme.Current.Panel, ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg]);
            foreach (var font in new[] { regular, UiScaling.Bold, UiScaling.Title })
            {
                var width = font.FindGlyph('0').AdvanceX;
                for (var c = '0'; c <= '9'; c++) Assert.Equal(width, font.FindGlyph(c).AdvanceX);
                for (var c = ' '; c <= '~'; c++)
                {
                    var glyph = font.FindGlyph(c);
                    Assert.Equal(MathF.Round(glyph.AdvanceX), glyph.AdvanceX);
                    Assert.Equal(MathF.Round(glyph.X0), glyph.X0); // one texel per pixel, on the pixel grid
                }
            }
        }
        finally
        {
            UiScaling.Shutdown();
            ImGui.DestroyContext(context);
        }
    }

    /// <summary>
    /// Ctrl+click opens a number field for typing. Closing it again without typing leaves the exact value, although the
    /// field shows fewer digits than the value has.
    /// </summary>
    [Theory]
    [InlineData(0.0004f)]
    [InlineData(-0.0004f)]
    [InlineData(35.0004f)]
    [InlineData(1234567.5f)]
    [InlineData(4.2f)]
    public void OpeningANumberFieldWithoutTypingKeepsItsValue(float start)
    {
        var context = ImGui.CreateContext();
        try
        {
            UiScaling.Setup(null);
            var io = ImGui.GetIO();
            unsafe { io.NativePtr->IniFilename = null; }
            io.DisplaySize = new Vector2(400, 300);
            io.DeltaTime = 1 / 60f;
            io.ConfigMacOSXBehaviors = false; // on a Mac, ImGui swaps Ctrl and Cmd
            var value = start;
            bool changed = false, typing = false;
            var at = Vector2.Zero;
            void Frame()
            {
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(Vector2.Zero);
                ImGui.SetNextWindowSize(new Vector2(400, 300));
                ImGui.Begin("w");
                changed |= Ui.Number("##n", ref value, 0.1f);
                at = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) / 2;
                ImGui.End();
                ImGui.Render();
                typing |= io.WantTextInput;
            }
            Frame();
            Frame();
            io.AddMousePosEvent(at.X, at.Y);
            io.AddKeyEvent(ImGuiKey.ModCtrl, true);
            Frame();
            io.AddMouseButtonEvent(0, true);
            Frame();
            io.AddMouseButtonEvent(0, false);
            io.AddKeyEvent(ImGuiKey.ModCtrl, false);
            for (var i = 0; i < 4; i++) Frame();
            Assert.True(typing, "Ctrl+click didn't open the field for typing");
            io.AddMousePosEvent(200, 250);
            Frame();
            io.AddMouseButtonEvent(0, true);
            Frame();
            io.AddMouseButtonEvent(0, false);
            for (var i = 0; i < 3; i++) Frame();
            Assert.False(io.WantTextInput);
            Assert.Equal(start, value);
            Assert.False(changed);
        }
        finally
        {
            UiScaling.Shutdown();
            ImGui.DestroyContext(context);
        }
    }

    /// <summary>Over a mixed selection, typing the value the shown object already has still counts as an edit of the others.</summary>
    [Fact]
    public void TypingIntoAMixedFieldIsAnEditEvenWithTheSameValue()
    {
        var context = ImGui.CreateContext();
        try
        {
            UiScaling.Setup(null);
            var io = ImGui.GetIO();
            unsafe { io.NativePtr->IniFilename = null; }
            io.DisplaySize = new Vector2(400, 300);
            io.DeltaTime = 1 / 60f;
            io.ConfigMacOSXBehaviors = false; // on a Mac, ImGui swaps Ctrl and Cmd
            var value = 5f;
            bool changed = false, typing = false;
            var at = Vector2.Zero;
            void Frame()
            {
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(Vector2.Zero);
                ImGui.SetNextWindowSize(new Vector2(400, 300));
                ImGui.Begin("w");
                changed |= Ui.Number("##n", ref value, 0.1f, unit: "m", mixed: !changed);
                at = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) / 2;
                ImGui.End();
                ImGui.Render();
                typing |= io.WantTextInput;
            }
            Frame();
            Frame();
            io.AddMousePosEvent(at.X, at.Y);
            io.AddKeyEvent(ImGuiKey.ModCtrl, true);
            Frame();
            io.AddMouseButtonEvent(0, true);
            Frame();
            io.AddMouseButtonEvent(0, false);
            io.AddKeyEvent(ImGuiKey.ModCtrl, false);
            for (var i = 0; i < 4; i++) Frame();
            Assert.True(typing, "Ctrl+click didn't open the field for typing");
            Assert.False(changed); // opening it isn't an edit
            Assert.Equal(5f, value);
            io.AddInputCharacter('5');
            for (var i = 0; i < 3; i++) Frame();
            Assert.True(changed);
            Assert.Equal(5f, value);
        }
        finally
        {
            UiScaling.Shutdown();
            ImGui.DestroyContext(context);
        }
    }

    /// <summary>A right click on a field's label offers its default, also for a field inside a nested struct.</summary>
    [Theory]
    [InlineData(1)] // Intensity
    [InlineData(5)] // Inner.Range: under the tree node
    public void AFieldsMenuResetsItToItsDefault(int row)
    {
        using var dir = new TempDir();
        using var assets = new Assets.AssetServer(new Assets.AssetConfig { Root = dir.Path, HotReload = false });
        var context = ImGui.CreateContext();
        try
        {
            UiScaling.Setup(null);
            var io = ImGui.GetIO();
            unsafe { io.NativePtr->IniFilename = null; }
            io.DisplaySize = new Vector2(500, 500);
            io.DeltaTime = 1 / 60f;
            var gui = new EditorGui(assets, new World(), new EntityLabels(new ObjectIcons()), new EditorExtensions());
            var value = new MenuSample { Intensity = 8, Inner = new Graphics.PointLight { Intensity = 8, Range = 80 } };
            var edits = 0;
            void Frame()
            {
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(Vector2.Zero);
                ImGui.SetNextWindowSize(new Vector2(500, 500));
                ImGui.Begin("w", ImGuiWindowFlags.NoTitleBar);
                if (gui.Fields(ref value)) edits++;
                ImGui.End();
                ImGui.Render();
            }
            void Click(Vector2 at, int button)
            {
                io.AddMousePosEvent(at.X, at.Y);
                Frame();
                io.AddMouseButtonEvent(button, true);
                Frame();
                io.AddMouseButtonEvent(button, false);
                Frame();
                Frame();
            }
            Frame();
            Frame();
            var style = ImGui.GetStyle();
            var line = 0f;
            ImGui.NewFrame();
            line = ImGui.GetFrameHeightWithSpacing();
            var text = ImGui.GetTextLineHeightWithSpacing();
            ImGui.EndFrame();
            // The tree node's row is a line of text, the others have a frame.
            var y = style.WindowPadding.Y + (row <= 2 ? row * line : 2 * line + text + (row - 3) * line) + line * 0.4f;
            var at = new Vector2(style.WindowPadding.X + 40, y);
            Click(at, 1);
            Assert.Equal(0, edits);
            Click(at + new Vector2(20, style.WindowPadding.Y + text * 1.5f), 0);
            Assert.Equal(1, edits);
            Assert.Equal(row == 1 ? (3f, 80f) : (8f, new Graphics.PointLight().Range), (value.Intensity, value.Inner.Range));
        }
        finally
        {
            UiScaling.Shutdown();
            ImGui.DestroyContext(context);
        }
    }

    /// <summary>Rows: 0 On, 1 Intensity, 2 the Inner node, 3 its Color, 4 its Intensity, 5 its Range.</summary>
    public struct MenuSample
    {
        public bool On;
        public float Intensity;
        public Graphics.PointLight Inner;

        public MenuSample()
        {
            Intensity = 3;
            Inner = new Graphics.PointLight();
        }
    }

    [Fact]
    public void WithoutTheDarkThemeThePanelsUseImGuisLightColoursAndStayReadable()
    {
        var context = ImGui.CreateContext();
        try
        {
            EditorTheme.Apply(dark: false);
            var t = EditorTheme.Current;
            Assert.NotSame(EditorTheme.Graphite, t);
            Assert.Equal(new Vector4(0.94f, 0.94f, 0.94f, 1f), t.Panel); // ImGui's light window
            foreach (var on in new[] { t.Panel, t.Field, t.Raised, t.Selection })
                foreach (var text in new[] { t.Text, t.Muted, t.Link, t.Error, t.Warning })
                    if (on != t.Selection || text == t.Text) Assert.True(EditorTheme.Contrast(text, on) >= 4.5f, $"{text} on {on}");
        }
        finally
        {
            EditorTheme.Apply(dark: true); // the theme is process-wide
            ImGui.DestroyContext(context);
        }
    }

    // ---------------------------------------------------------------- platform

    [Fact]
    public void EveryKeyMapsToAnImGuiKey()
    {
        foreach (var key in Enum.GetValues<Key>())
        {
            if (key == Key.None) continue;
            Assert.NotEqual(ImGuiKey.None, ImGuiPlatform.ToImGuiKey(key));
        }
        Assert.Equal(ImGuiKey.None, ImGuiPlatform.ToImGuiKey(Key.None));
        Assert.Equal(ImGuiKey._0, ImGuiPlatform.ToImGuiKey(Key.Zero));
        Assert.Equal(ImGuiKey.A, ImGuiPlatform.ToImGuiKey(Key.A));
        Assert.Equal(ImGuiKey.RightArrow, ImGuiPlatform.ToImGuiKey(Key.Right));
        Assert.Equal(ImGuiKey.LeftCtrl, ImGuiPlatform.ToImGuiKey(Key.LeftControl));
        Assert.Equal(ImGuiKey.GraveAccent, ImGuiPlatform.ToImGuiKey(Key.Grave));
        Assert.Equal(ImGuiKey.KeypadEnter, ImGuiPlatform.ToImGuiKey(Key.KeypadEnter));
        Assert.Equal(ImGuiKey.Menu, ImGuiPlatform.ToImGuiKey(Key.Menu));
        // No two keys share an ImGui key.
        var mapped = Enum.GetValues<Key>().Where(k => k != Key.None).Select(ImGuiPlatform.ToImGuiKey).ToList();
        Assert.Equal(mapped.Count, mapped.Distinct().Count());
    }

    [Fact]
    public void CursorShapesFollowImGuisCursor()
    {
        Assert.Equal(CursorShape.IBeam, ImGuiPlatform.ToCursorShape(ImGuiMouseCursor.TextInput));
        Assert.Equal(CursorShape.PointingHand, ImGuiPlatform.ToCursorShape(ImGuiMouseCursor.Hand));
        Assert.Equal(CursorShape.ResizeNWSE, ImGuiPlatform.ToCursorShape(ImGuiMouseCursor.ResizeNWSE));
        Assert.Equal(CursorShape.NotAllowed, ImGuiPlatform.ToCursorShape(ImGuiMouseCursor.NotAllowed));
        Assert.Equal(CursorShape.Default, ImGuiPlatform.ToCursorShape(ImGuiMouseCursor.None));
    }

    [Fact]
    public void TheImeAreaIsACaretAtTheInputPositionWhileTextIsTyped()
    {
        Assert.Equal(new RectI(120, 48, 1, 17), ImGuiPlatform.TextInputArea(true, new Vector2(120.6f, 48.2f), 16.5f));
        Assert.Null(ImGuiPlatform.TextInputArea(false, new Vector2(120, 48), 16));
    }

    [Fact]
    public void InputChangesBecomeImGuiEventsOnce()
    {
        var devices = new InputDevices();
        var platform = new ImGuiPlatform(devices, null);
        var events = new EventLog();

        devices.BeginFrame();
        devices.SetKey(Key.LeftControl, true);
        devices.SetKey(Key.C, true);
        devices.SetMouseButton(Yeti.Input.MouseButton.Left, true);
        devices.SetMouseButton(Yeti.Input.MouseButton.Back, true);
        devices.SetMousePosition(new Vector2(12.75f, 30.5f));
        devices.SetMouseWheel(-1f);
        devices.AddText('é');
        platform.Poll(events, focused: true);
        Assert.Contains("key ModCtrl down", events.Lines);
        Assert.Contains("key LeftCtrl down", events.Lines);
        Assert.Contains("key C down", events.Lines);
        Assert.Contains("mouse 0 down", events.Lines);
        Assert.Contains("mouse 4 down", events.Lines); // back is ImGui's button 4, as rlImGui mapped it
        Assert.Contains("pos 12,30", events.Lines);   // whole pixels, as rlImGui's GetMouseX/Y gave
        Assert.Contains("wheel 0,-1", events.Lines);
        Assert.Contains("char é", events.Lines);
        Assert.DoesNotContain(events.Lines, l => l.StartsWith("focus", StringComparison.Ordinal));

        // Held keys send nothing more; releases and focus changes are sent once.
        events.Lines.Clear();
        devices.BeginFrame();
        devices.SetKey(Key.LeftControl, true);
        devices.SetKey(Key.C, false);
        devices.SetMouseButton(Yeti.Input.MouseButton.Left, false);
        devices.SetMouseButton(Yeti.Input.MouseButton.Back, true);
        platform.Poll(events, focused: false);
        Assert.Equal(["focus False", "key C up", "mouse 0 up"], events.Lines.Where(l => !l.StartsWith("pos", StringComparison.Ordinal) && !l.StartsWith("wheel", StringComparison.Ordinal)).OrderBy(l => l, StringComparer.Ordinal));
    }

    // ---------------------------------------------------------------- fakes

    private sealed class FakeList(int vertexCount, ushort[] indices, params ImGuiDrawCommand[] commands)
    {
        public readonly ushort[] Indices = indices;
        public readonly ImGuiDrawCommand[] Commands = commands;
        public int VertexCount = vertexCount;
        public byte[] Vertices = [];
    }

    private sealed class FakeDrawData : IImGuiDrawData
    {
        private readonly FakeList[] _lists;

        public FakeDrawData(Vector2 size, Vector2 scale, params FakeList[] lists)
        {
            DisplaySize = size;
            FramebufferScale = scale;
            _lists = lists;
            for (var l = 0; l < lists.Length; l++)
            {
                var floats = new float[lists[l].VertexCount * ImGuiRenderer.VertexSize / sizeof(float)];
                for (var i = 0; i < lists[l].VertexCount; i++) floats[i * 5] = 1000 + l * 4 + i; // x, recognisable per list
                lists[l].Vertices = MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();
            }
        }

        public Vector2 DisplayPos => Vector2.Zero;

        public Vector2 DisplaySize { get; }

        public Vector2 FramebufferScale { get; }

        public int ListCount => _lists.Length;

        public ReadOnlySpan<byte> Vertices(int list) => _lists[list].Vertices;

        public ReadOnlySpan<ushort> Indices(int list) => _lists[list].Indices;

        public int CommandCount(int list) => _lists[list].Commands.Length;

        public ImGuiDrawCommand Command(int list, int index) => _lists[list].Commands[index];
    }

    private sealed class EventLog : IImGuiInputEvents
    {
        public readonly List<string> Lines = [];

        public void Key(ImGuiKey key, bool down) => Lines.Add($"key {key} {(down ? "down" : "up")}");

        public void MouseButton(int button, bool down) => Lines.Add($"mouse {button} {(down ? "down" : "up")}");

        public void MousePosition(float x, float y) => Lines.Add($"pos {x},{y}");

        public void Wheel(float x, float y) => Lines.Add($"wheel {x},{y}");

        public void Focus(bool focused) => Lines.Add($"focus {focused}");

        public void Character(char c) => Lines.Add($"char {c}");
    }
}
