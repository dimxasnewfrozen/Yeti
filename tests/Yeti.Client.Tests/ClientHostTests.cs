using System.Numerics;
using Yeti.Graphics;
using Yeti.UI;

namespace Yeti.Client.Tests;

/// <summary>
/// Client parts that need an app but not a window: <see cref="ClientFeatures"/> opt-outs, UI layout and render-target
/// bookkeeping (with the GPU calls replaced).
/// </summary>
public class ClientHostTests
{
    // ---------------------------------------------------------------- feature opt-outs

    public static TheoryData<ClientFeatures> FeatureSets()
    {
        var data = new TheoryData<ClientFeatures> { ClientFeatures.All, ClientFeatures.None };
        foreach (var f in new[] { ClientFeatures.Input, ClientFeatures.Audio, ClientFeatures.UI, ClientFeatures.Particles, ClientFeatures.Animation })
        {
            data.Add(f);
            data.Add(ClientFeatures.All & ~f);
        }
        return data;
    }

    [Theory, MemberData(nameof(FeatureSets))]
    public void Each_feature_set_builds_and_adds_only_its_parts(ClientFeatures features)
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin(new WindowConfig { Features = features })); // building opens no window
        bool Has(ClientFeatures f) => (features & f) != 0;

        Assert.Equal(Has(ClientFeatures.Input), app.HasPlugin<Input.InputBackendPlugin>());
        Assert.Equal(Has(ClientFeatures.Audio), app.Resources.Contains<Yeti.Audio.AudioPlayer>());
        Assert.Equal(Has(ClientFeatures.UI), app.HasPlugin<UiPlugin>());
        Assert.Equal(Has(ClientFeatures.UI), app.Resources.Contains<UiFocus>());
        Assert.Equal(Has(ClientFeatures.Particles), app.Resources.Contains<Particles>());
        Assert.Equal(Has(ClientFeatures.Animation), app.Resources.Contains<Animators>());
        // The core is always there.
        Assert.True(app.Resources.Contains<Window>() && app.Resources.Contains<Cameras>() && app.Resources.Contains<Draw>()
                    && app.Resources.Contains<Textures>() && app.Resources.Contains<Fonts>() && app.Resources.Contains<Meshes>()
                    && app.Resources.Contains<Models>() && app.Resources.Contains<Lighting>() && app.Resources.Contains<RenderTargets>()
                    && app.Resources.Contains<Shaders>() && app.Resources.Contains<RenderPipeline>());
        Assert.IsType<ClientRunner>(app.Runner);
    }

    [Fact]
    public void UI_without_core_input_throws_a_clear_error_and_works_once_left_out()
    {
        var app = new App(new AppConfig { DefaultPlugins = DefaultPlugins.All & ~DefaultPlugins.Input });
        var e = Assert.Throws<InvalidOperationException>(() => app.AddPlugin(new ClientPlugin()));
        Assert.Contains("UiPlugin", e.Message);
        Assert.Contains("Input", e.Message);

        var ok = new App(new AppConfig { DefaultPlugins = DefaultPlugins.All & ~DefaultPlugins.Input });
        ok.AddPlugin(new ClientPlugin(new WindowConfig { Features = ClientFeatures.All & ~ClientFeatures.UI & ~ClientFeatures.Input }));
        Assert.False(ok.HasPlugin<UiPlugin>());
    }

    [Fact]
    public void The_client_without_core_assets_throws_a_clear_error()
    {
        var app = new App(new AppConfig { DefaultPlugins = DefaultPlugins.All & ~DefaultPlugins.Assets & ~DefaultPlugins.Scenes });
        var e = Assert.Throws<InvalidOperationException>(() => app.AddPlugin(new ClientPlugin()));
        Assert.Contains("AssetsPlugin", e.Message);
    }

    // ---------------------------------------------------------------- UI layout

    private static App UiApp(Vector2 window, out UiFrame frame)
    {
        var app = new App();
        frame = new UiFrame();
        app.AddSystem(Phase.PostUpdate, new UiLayoutSystem(frame, new Window("t", (int)window.X, (int)window.Y)));
        app.Startup();
        return app;
    }

    private static Rect Computed(Entity e) => e.Get<UiComputedRect>().Rect;

    private static Entity Child(App app, Entity parent, UiRect rect)
    {
        var e = app.World.CreateEntity(rect);
        parent.AddChild(e);
        return e;
    }

    [Fact]
    public void Anchors_offsets_and_presets_resolve_in_window_pixels()
    {
        var app = UiApp(new Vector2(800, 600), out _);
        var canvas = app.World.CreateEntity(new UiCanvas { Mode = UiScaleMode.ConstantPixel });
        var full = Child(app, canvas, UiRect.Stretch(new Vector4(10, 20, 30, 40)));
        var center = Child(app, canvas, UiRect.Center(new Vector2(100, 50)));
        var topLeft = Child(app, canvas, UiRect.TopLeft(new Vector2(5, 6), new Vector2(7, 8)));
        var bottomRight = Child(app, canvas, UiRect.Anchored(Vector2.One, new Vector2(-10, -10), new Vector2(40, 20)));
        var bar = Child(app, canvas, UiRect.StretchHorizontal(30, top: 4));
        var nested = Child(app, full, UiRect.Stretch(new Vector4(1, 1, 1, 1)));
        app.Update(1.0 / 60);

        Assert.Equal(new Rect(0, 0, 800, 600), Computed(canvas));
        Assert.Equal(new Rect(10, 20, 760, 540), Computed(full));
        Assert.Equal(new Rect(350, 275, 100, 50), Computed(center));
        Assert.Equal(new Rect(5, 6, 7, 8), Computed(topLeft));
        Assert.Equal(new Rect(750, 570, 40, 20), Computed(bottomRight)); // pivot = anchor: its bottom-right 10 px in
        Assert.Equal(new Rect(0, 4, 800, 30), Computed(bar));
        Assert.Equal(new Rect(11, 21, 758, 538), Computed(nested));
        // Offsets past the anchors clamp to zero size.
        Assert.Equal(new Rect(5, 5, 0, 0), UiLayoutSystem.Resolve(new UiRect { OffsetMin = new Vector2(5), OffsetMax = new Vector2(2) }, new Rect(0, 0, 100, 100)));
    }

    [Theory]
    [InlineData(1280, 720, 0.5f, 1f)]
    [InlineData(2560, 1440, 0.5f, 2f)]
    [InlineData(2560, 720, 0f, 2f)]  // match width
    [InlineData(2560, 720, 1f, 1f)]  // match height
    [InlineData(2560, 720, 0.5f, 1.41421354f)] // geometric blend
    public void ScaleWithScreen_matches_width_height_or_a_blend(float w, float h, float match, float scale)
    {
        var canvas = new UiCanvas { ReferenceResolution = new Vector2(1280, 720), Match = match };
        Assert.Equal(scale, UiLayoutSystem.CanvasScale(canvas, new Vector2(w, h)), 1e-4f);
    }

    [Fact]
    public void Canvas_scale_falls_back_to_one_for_degenerate_settings()
    {
        Assert.Equal(1f, UiLayoutSystem.CanvasScale(new UiCanvas { Mode = UiScaleMode.ConstantPixel }, new Vector2(4000, 3000)));
        Assert.Equal(1f, UiLayoutSystem.CanvasScale(new UiCanvas { Mode = UiScaleMode.Fit }, new Vector2(1280, 1440))); // the smaller of both
        Assert.Equal(2f, UiLayoutSystem.CanvasScale(new UiCanvas { Mode = UiScaleMode.Fit }, new Vector2(5000, 1440)));
        Assert.Equal(1f, UiLayoutSystem.CanvasScale(new UiCanvas { ReferenceResolution = Vector2.Zero }, new Vector2(800, 600)));
        Assert.Equal(1f, UiLayoutSystem.CanvasScale(new UiCanvas(), Vector2.Zero)); // minimized window
    }

    [Fact]
    public void Scaled_canvases_lay_out_in_units_and_report_their_scale()
    {
        var app = UiApp(new Vector2(2560, 1440), out _);
        var canvas = app.World.CreateEntity(new UiCanvas()); // 1280 x 720 reference: scale 2
        var box = Child(app, canvas, UiRect.TopLeft(new Vector2(10, 10), new Vector2(100, 40)));
        app.Update(1.0 / 60);
        Assert.Equal(new Rect(20, 20, 200, 80), Computed(box));
        Assert.Equal(2f, box.Get<UiComputedRect>().Scale);
    }

    [Fact]
    public void Stacks_place_children_with_spacing_padding_alignment_and_flex()
    {
        var app = UiApp(new Vector2(800, 600), out _);
        var canvas = app.World.CreateEntity(new UiCanvas { Mode = UiScaleMode.ConstantPixel });
        var column = Child(app, canvas, UiRect.TopLeft(Vector2.Zero, new Vector2(200, 300)));
        column.Add(new UiStack(UiAxis.Vertical, spacing: 10) { Padding = new Vector4(5, 5, 5, 5) });
        var a = Child(app, column, UiRect.TopLeft(Vector2.Zero, new Vector2(50, 40)));
        var b = Child(app, column, UiRect.TopLeft(Vector2.Zero, new Vector2(80, 20)));
        var hidden = Child(app, column, UiRect.TopLeft(Vector2.Zero, new Vector2(80, 20)));
        hidden.AddTag<UiHidden>();
        var c = Child(app, column, UiRect.TopLeft(Vector2.Zero, new Vector2(60, 30)));
        app.Update(1.0 / 60);
        Assert.Equal(new Rect(5, 5, 50, 40), Computed(a));
        Assert.Equal(new Rect(5, 55, 80, 20), Computed(b));
        Assert.Equal(new Rect(5, 85, 60, 30), Computed(c)); // the hidden one takes no room

        // Centered and controlling child size: children fill the cross axis; flexible ones share the leftover.
        var row = Child(app, canvas, UiRect.TopLeft(new Vector2(0, 400), new Vector2(300, 50)));
        row.Add(new UiStack(UiAxis.Horizontal, 0, UiAlignment.Center, controlChildSize: true));
        var fixedW = Child(app, row, UiRect.TopLeft(Vector2.Zero, new Vector2(100, 10)));
        var flex = Child(app, row, UiRect.TopLeft(Vector2.Zero, new Vector2(50, 10)));
        flex.Add(new UiLayoutElement { Flexible = new Vector2(1, 0) });
        app.Update(1.0 / 60);
        Assert.Equal(new Rect(0, 400, 100, 50), Computed(fixedW));
        Assert.Equal(new Rect(100, 400, 200, 50), Computed(flex));

        // Without flex, centered children are centered as a group.
        flex.Remove<UiLayoutElement>();
        app.Update(1.0 / 60);
        Assert.Equal(new Rect(75, 400, 100, 50), Computed(fixedW));
        Assert.Equal(new Rect(175, 400, 50, 50), Computed(flex));
    }

    [Fact]
    public void Frame_orders_canvases_and_inherits_masks_and_disabled_state()
    {
        var app = UiApp(new Vector2(800, 600), out var frame);
        var top = app.World.CreateEntity(new UiCanvas { Mode = UiScaleMode.ConstantPixel, SortOrder = 5 });
        var bottom = app.World.CreateEntity(new UiCanvas { Mode = UiScaleMode.ConstantPixel, SortOrder = -1 });
        var panel = Child(app, bottom, UiRect.TopLeft(new Vector2(100, 100), new Vector2(50, 50)));
        panel.Add(new UiMask());
        panel.AddTag<UiDisabled>();
        var button = Child(app, panel, UiRect.TopLeft(new Vector2(40, 40), new Vector2(30, 30))); // sticks out of the mask
        button.Add(new UiButton());
        var hiddenCanvas = app.World.CreateEntity(new UiCanvas());
        hiddenCanvas.AddTag<UiHidden>();
        app.Update(1.0 / 60);

        var nodes = frame.Nodes.ToArray();
        Assert.Equal([bottom, panel, button, top], nodes.Select(n => n.Entity));
        Assert.Equal([0, 0, 0, 1], nodes.Select(n => n.Canvas));
        var b = nodes[2];
        Assert.True(b.Disabled); // from its UiDisabled parent
        Assert.False(b.Selectable);
        Assert.True(b.Blocks);
        Assert.Equal(new Rect(100, 100, 50, 50), b.Clip);
        Assert.True(b.Hit(new Vector2(145, 145)));
        Assert.False(b.Hit(new Vector2(165, 165))); // inside the button, outside the mask
        Assert.True(button.Has<UiInteractable>());
        Assert.False(nodes[3].HasClip);
        var none = UiLayoutSystem.Intersect(new Rect(100, 100, 50, 50), new Rect(200, 200, 10, 10)); // disjoint: empty
        Assert.Equal((0f, 0f), (none.Width, none.Height));
        Assert.Equal(new Rect(1, 2, 3, 4), UiLayoutSystem.Intersect(UiFrame.NoClip, new Rect(1, 2, 3, 4))); // no clip: unchanged
    }

    // ---------------------------------------------------------------- render-target bookkeeping

    private sealed class FakeGpu
    {
        public readonly List<(int W, int H)> Allocated = [];
        public readonly List<uint> Freed = [];
        private uint _next = 1;

        public RenderTargets Install(App app)
        {
            var targets = app.Resources.Get<RenderTargets>();
            targets.IsWindowOpen = () => true;
            targets.AllocateNative = (w, h, _) =>
            {
                Allocated.Add((w, h));
                var id = _next++;
                return new DeviceTarget(new Backend.GpuTexture(id + 1000), new Backend.GpuTexture(id), w, h); // the depth stands for the target
            };
            targets.FreeNative = native => Freed.Add(native.Depth.Value);
            return targets;
        }
    }

    private static App ClientApp()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin(new WindowConfig { Features = ClientFeatures.None }));
        return app;
    }

    [Fact]
    public void Render_targets_need_the_window_and_a_positive_size()
    {
        var targets = ClientApp().Resources.Get<RenderTargets>();
        var e = Assert.Throws<InvalidOperationException>(() => targets.Create(64, 64));
        Assert.Contains("OnStartup", e.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => targets.Create(0, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => targets.Create(64, -1));
        Assert.False(targets.IsLoaded(default));
        Assert.Equal(Vector2.Zero, targets.Size(default));
        Assert.Equal(default, targets.CurrentTexture(default));
    }

    [Fact]
    public void Render_target_sizes_follow_resizes_while_handles_keep_their_creation_size()
    {
        var app = ClientApp();
        var gpu = new FakeGpu();
        var targets = gpu.Install(app);
        var a = targets.Create(320, 180);
        var b = targets.Create(64, 64, TextureFilter.Point);
        Assert.Equal(2, targets.Count);
        Assert.True(a.IsValid);
        Assert.NotEqual(a, b);
        Assert.Equal((320, 180), (a.Width, a.Height));
        Assert.Equal(new Vector2(320, 180), targets.Size(a));
        Assert.True(a.Texture.Id < 0, "a render target's texture is an external texture entry");

        targets.Resize(a, 640, 360);
        Assert.Equal(new Vector2(640, 360), targets.Size(a));
        Assert.Equal((320, 180), (a.Texture.Width, a.Texture.Height)); // the handle keeps its creation size
        var current = targets.CurrentTexture(a);
        Assert.Equal((a.Texture.Id, 640, 360), (current.Id, current.Width, current.Height));
        Assert.True(targets.TrySize(a.Id, out var w, out var h));
        Assert.Equal((640, 360), (w, h));
        Assert.Equal([(320, 180), (64, 64), (640, 360)], gpu.Allocated);
        Assert.Equal([1u], gpu.Freed); // the old framebuffer

        targets.Resize(a, 640, 360); // unchanged: nothing reallocated
        Assert.Equal(3, gpu.Allocated.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => targets.Resize(a, 0, 10));

        targets.Release(a);
        Assert.False(targets.IsLoaded(a));
        Assert.Equal(Vector2.Zero, targets.Size(a));
        Assert.Equal(default, targets.CurrentTexture(a));
        Assert.False(targets.TrySize(a.Id, out _, out _));
        Assert.Equal(1, targets.Count);
        targets.Release(a); // twice: harmless
        targets.Resize(a, 10, 10); // a released target: ignored
        Assert.Equal(1, targets.Count);
        Assert.Equal(3, gpu.Allocated.Count);

        targets.UnloadAll();
        Assert.Equal(0, targets.Count);
        Assert.False(targets.IsLoaded(b));
        Assert.Contains(2u, gpu.Freed);
        var c = targets.Create(8, 8); // ids start again after an unload
        Assert.Equal(1, c.Id);
    }
}
