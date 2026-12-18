using System.Numerics;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Localization;
using Yeti.Testing;
using Yeti.Transforms;
using Yeti.UI;

namespace Yeti.Client.Tests;

/// <summary>
/// M18 phase B UI building blocks without a window: world-space anchors, floating text, rich text parsing and
/// measuring, slot grid drag and drop by mouse and gamepad, and localized UI text.
/// </summary>
public class UiBuildingBlocksTests
{
    // ---------------------------------------------------------------- helpers

    /// <summary>A camera at (0, 0, 10) looking down -Z into an 800x600 window.</summary>
    private static CameraView View(Vector3? position = null) =>
        CameraView.From3D(default, new Camera3D(), Matrix4x4.CreateTranslation(position ?? new Vector3(0, 0, 10)), 800, 600);

    /// <summary>Half the size per character, icons by their source aspect, no spacing.</summary>
    private sealed class FakeMetrics : IRichMetrics
    {
        public float Advance(Font font, int codePoint, float size) => size * 0.5f;
        public float Spacing(Font font, float size) => 0f;
        public float IconAspect(in RichTextIcon icon) => icon.Source.IsEmpty ? 1f : icon.Source.Width / icon.Source.Height;
    }

    private static readonly FakeMetrics Metrics = new();

    private static RichText Rich()
    {
        var rich = RichText.Headless();
        rich.SetIcon("gold", Texture.FromAssetId(3), new Rect(0, 0, 16, 16));
        rich.SetIcon("wide", Texture.FromAssetId(3), new Rect(0, 0, 32, 16));
        return rich;
    }

    private static Vector2 Measure(RichText rich, string text, float size, float maxWidth = float.PositiveInfinity) =>
        RichLayout.Measure(rich, Metrics, text, default, size, 1f, maxWidth);

    // ---------------------------------------------------------------- world-space projection

    [Fact]
    public void A_point_in_front_projects_to_the_screen_and_a_point_behind_hides()
    {
        var view = View();
        var anchor = new UiWorldAnchor(Vector3.Zero);
        Assert.True(UiWorldProjection.Project(in view, Vector3.Zero, in anchor, 128, out var s));
        Assert.Equal(new Vector2(400, 300), s.ScreenPosition);
        Assert.True(s.OnScreen && s.Visible && !s.Behind);
        Assert.Equal(10f, s.Distance, 1e-4f);

        Assert.False(UiWorldProjection.Project(in view, new Vector3(0, 0, 20), in anchor, 128, out s)); // behind the camera
        Assert.True(s.Behind);
        Assert.False(UiWorldProjection.Project(in view, new Vector3(500, 0, 0), in anchor, 128, out _)); // far off-screen: culled
    }

    [Fact]
    public void Clamped_anchors_stay_on_the_screen_edge_on_the_side_of_the_point_even_behind_the_camera()
    {
        var view = View();
        var anchor = new UiWorldAnchor(Vector3.Zero) { Edge = UiEdgeMode.Clamp, EdgeMargin = 20 };
        Assert.True(UiWorldProjection.Project(in view, new Vector3(100, 0, 0), in anchor, 128, out var s));
        Assert.True(s.Clamped && !s.OnScreen);
        Assert.Equal(780f, s.ScreenPosition.X, 1e-3f); // right edge minus the margin
        Assert.Equal(300f, s.ScreenPosition.Y, 1e-3f);
        Assert.Equal(new Vector2(1, 0), s.EdgeDirection);

        Assert.True(UiWorldProjection.Project(in view, new Vector3(-5, 0, 30), in anchor, 128, out s)); // behind, to the left
        Assert.True(s.Behind && s.Clamped);
        Assert.Equal(20f, s.ScreenPosition.X, 1e-3f);

        Assert.True(UiWorldProjection.Project(in view, new Vector3(0, 0, 0), in anchor, 128, out s)); // inside: not clamped
        Assert.False(s.Clamped);
    }

    [Fact]
    public void Distance_fades_and_scales_the_element()
    {
        var view = View();
        var anchor = new UiWorldAnchor(Vector3.Zero) { FadeStart = 5, FadeEnd = 15, ReferenceDistance = 5, MinScale = 0.6f };
        Assert.True(UiWorldProjection.Project(in view, Vector3.Zero, in anchor, 128, out var s)); // 10 m away
        Assert.Equal(0.5f, s.Alpha, 1e-4f);
        Assert.Equal(0.6f, s.Scale, 1e-4f); // 5/10 = 0.5, clamped up to MinScale
        Assert.True(UiWorldProjection.Project(in view, new Vector3(0, 0, 7), in anchor, 128, out s)); // 3 m: opaque, 5/3 scale
        Assert.Equal(1f, s.Alpha);
        Assert.Equal(5f / 3f, s.Scale, 1e-4f);
        Assert.False(UiWorldProjection.Project(in view, new Vector3(0, 0, -10), in anchor, 128, out _)); // 20 m: past FadeEnd
    }

    private static TestApp AnchorApp(out Entity canvas, UiWorldSpace? worldSpace = null, Localizer? localizer = null, IUiTextMeasure? measure = null) =>
        AnchorApp(out canvas, out _, worldSpace, localizer, measure);

    private static TestApp AnchorApp(out Entity canvas, out UiFrame frame, UiWorldSpace? worldSpace = null, Localizer? localizer = null, IUiTextMeasure? measure = null)
    {
        Entity made = default;
        var nodes = new UiFrame();
        frame = nodes;
        var t = TestApp.Create(app =>
        {
            var window = new Window("t", 800, 600);
            app.Resources.Insert(window);
            var cameras = new Cameras(app.World, window);
            app.AddSystem(Phase.PostUpdate, new UiLayoutSystem(nodes, window, measure, cameras, worldSpace ?? new UiWorldSpace(), localizer));
            app.World.CreateEntity(new Camera3D(), new Transform3D(new Vector3(0, 0, 10)));
            made = app.World.CreateEntity(new UiCanvas { Mode = UiScaleMode.ConstantPixel });
        });
        canvas = made;
        return t;
    }

    private static Entity Anchor(Entity canvas, UiWorldAnchor anchor, Vector2 size)
    {
        var e = canvas.World.CreateEntity(UiRect.BottomCenter(Vector2.Zero, size), anchor);
        canvas.AddChild(e);
        return e;
    }

    [Fact]
    public void The_layout_places_anchored_elements_on_their_targets_far_to_near_and_hides_ones_behind()
    {
        using var t = AnchorApp(out var canvas, out var frame);
        var near = t.World.CreateEntity(new Transform3D(new Vector3(0, 0, 5)));
        var far = t.World.CreateEntity(new Transform3D(new Vector3(0, 0, -20)));
        var behind = t.World.CreateEntity(new Transform3D(new Vector3(0, 0, 30)));
        var a = Anchor(canvas, new UiWorldAnchor(near), new Vector2(100, 20));
        var b = Anchor(canvas, new UiWorldAnchor(far), new Vector2(100, 20));
        var c = Anchor(canvas, new UiWorldAnchor(behind), new Vector2(100, 20));
        var bar = t.World.CreateEntity(UiRect.Stretch(), new UiPanel(Color.Red), new UiAnchorPart(UiAnchorShow.OnScreen));
        var arrow = t.World.CreateEntity(UiRect.Stretch(), new UiPanel(Color.Gold), new UiAnchorPart(UiAnchorShow.OffScreen));
        a.AddChild(bar);
        a.AddChild(arrow);
        t.Step();

        Assert.Equal(new Rect(350, 280, 100, 20), a.Get<UiComputedRect>().Rect); // bottom-center on the projected point
        Assert.True(b.Get<UiWorldAnchorState>().Visible);
        Assert.False(c.Get<UiWorldAnchorState>().Visible);
        Assert.True(c.Get<UiWorldAnchorState>().Behind);
        Assert.True(frame.IndexOf(b) < frame.IndexOf(a)); // far first: the near one draws on top
        Assert.Equal(-1, frame.IndexOf(c));
        Assert.True(frame.IndexOf(bar) > 0);
        Assert.Equal(-1, frame.IndexOf(arrow)); // the off-screen part only shows when clamped

        near.Get<Transform3D>().Position = new Vector3(0, 0, 40); // behind now, but clamped: the arrow shows instead
        a.Get<UiWorldAnchor>().Edge = UiEdgeMode.Clamp;
        t.Step();
        Assert.True(a.Get<UiWorldAnchorState>().Clamped);
        Assert.Equal(-1, frame.IndexOf(bar));
        Assert.True(frame.IndexOf(arrow) > 0);
    }

    [Fact]
    public void Occlusion_uses_the_game_s_hook_and_can_fade_instead_of_hiding()
    {
        var world = new UiWorldSpace();
        var blocked = true;
        world.Occlusion = (from, to, target) => blocked;
        using var t = AnchorApp(out var canvas, out var frame, world);
        var target = t.World.CreateEntity(new Transform3D(Vector3.Zero));
        var a = Anchor(canvas, new UiWorldAnchor(target) { TestOcclusion = true }, new Vector2(10, 10));
        t.Step();
        Assert.True(a.Get<UiWorldAnchorState>().Occluded);
        Assert.Equal(-1, frame.IndexOf(a));
        world.OccludedAlpha = 0.25f;
        t.Step();
        Assert.Equal(0.25f, frame.Nodes[frame.IndexOf(a)].Alpha, 1e-4f);
        blocked = false;
        t.Step();
        Assert.False(a.Get<UiWorldAnchorState>().Occluded);
    }

    [Fact]
    public void Steady_state_world_space_ui_with_500_anchors_allocates_nothing()
    {
        var world = new UiWorldSpace { Occlusion = static (from, to, target) => false, OcclusionInterval = 4 };
        using var t = AnchorApp(out var canvas, out var nodes, world);
        var targets = new Entity[500];
        for (var i = 0; i < targets.Length; i++)
        {
            // A grid of targets in front of the camera, some behind it and some off to the side.
            var p = new Vector3(i % 25 - 12, i / 25 % 5, -(i / 125) * 10f + (i % 50 == 0 ? 30 : 0));
            targets[i] = t.World.CreateEntity(new Transform3D(p));
            var plate = Anchor(canvas, new UiWorldAnchor(targets[i], new Vector3(0, 2, 0))
            {
                ReferenceDistance = 10, MinScale = 0.5f, FadeStart = 20, FadeEnd = 60, TestOcclusion = i % 3 == 0,
                Edge = i % 7 == 0 ? UiEdgeMode.Clamp : UiEdgeMode.Hide,
            }, new Vector2(80, 12));
            var health = t.World.CreateEntity(UiRect.Stretch(new Vector4(1)), new UiPanel(Color.Red));
            plate.AddChild(health);
        }
        t.Step(5); // the first frames add the computed state components

        var frame = 0;
        Action run = () =>
        {
            for (var k = 0; k < 10; k++)
            {
                frame++;
                for (var i = 0; i < targets.Length; i += 5) targets[i].Get<Transform3D>().Position.X += MathF.Sin(frame * 0.1f) * 0.05f;
                t.Step();
            }
        };
        run();
        Allocations.AssertNone(run);
        Assert.True(nodes.Count > 500); // most plates and their bars are laid out
    }

    // ---------------------------------------------------------------- floating text

    [Fact]
    public void Floating_text_reuses_its_pool_and_allocates_nothing()
    {
        var text = new FloatingText(capacity: 8);
        var style = new FloatingTextStyle { Duration = 1f, Prefix = "-" };
        for (var i = 0; i < 20; i++) text.Spawn(new Vector3(i, 0, 0), i, style);
        Assert.Equal(8, text.ActiveCount); // full: the oldest entries were reused
        var view = View();
        Assert.Equal(8, text.Project(in view, null));
        Assert.Equal("-19", new string(text.Digits(Array.FindIndex(text.Entries.ToArray(), e => e.World.X == 19))));
        text.Update(0.5f);
        Assert.Equal(8, text.ActiveCount);
        text.Update(0.6f);
        Assert.Equal(0, text.ActiveCount);

        text.Spawn(new Vector3(0, 0, 30), "behind", style); // behind the camera: not drawn
        Assert.Equal(0, text.Project(in view, null));

        var n = 0;
        Action run = () =>
        {
            for (var k = 0; k < 50; k++)
            {
                text.Spawn(new Vector3(k % 5, 0, 0), n++, style);
                text.Spawn(new Vector3(0, k % 3, 0), "Crit!", style);
                text.Update(0.05f);
                text.Project(in view, null);
            }
        };
        run();
        Allocations.AssertNone(run);
        Assert.True(text.ActiveCount <= text.Capacity);
    }

    [Fact]
    public void Floating_text_rises_pops_and_fades()
    {
        var text = new FloatingText(capacity: 4);
        var style = new FloatingTextStyle { Velocity = new Vector2(0, -100), Spread = 0, Duration = 1, FadeOut = 0.5f, PopScale = 2, PopTime = 0.2f };
        text.Spawn(Vector3.Zero, 5, style);
        var view = View();
        text.Project(in view, null);
        var start = text.Entries[0].Screen;
        Assert.Equal((1f, 2f), FloatingText.Animate(in text.Entries[0]));
        text.Update(0.75f);
        text.Project(in view, null);
        Assert.Equal(start.Y - 75f, text.Entries[0].Screen.Y, 1e-3f);
        Assert.Equal((0.5f, 1f), FloatingText.Animate(in text.Entries[0]));
    }

    // ---------------------------------------------------------------- rich text

    [Fact]
    public void Markup_parses_tags_escapes_and_leaves_unknown_tags_literal()
    {
        var rich = Rich();
        Assert.Equal("Hi <3 x", rich.Strip("<b>Hi</b> <<3 <color=red>x</color>"));
        Assert.Equal("a <foo> b < c", rich.Strip("a <foo> b < c"));
        Assert.Equal("Pay 5 now", rich.Strip("Pay <icon=gold>5 now"));
        Assert.Equal("a<<b", RichText.Escape("a<b"));
        Assert.Equal("a<b", rich.Strip(RichText.Escape("a<b")));
        Assert.Equal("<color=nope>x", rich.Strip("<color=nope>x")); // an unknown color is not a tag

        var r = new RichReader(rich, "<b><i>A</i></b><color=#ff000080>B</color><size=200%>C</size><link=shop>D</link>E", new Color(255, 255, 255, 128), 10, 1, true);
        var tokens = new List<RichToken>();
        while (r.Next(out var tok)) tokens.Add(tok);
        Assert.Equal(5, tokens.Count);
        Assert.True(tokens[0].Style.Bold && tokens[0].Style.Italic);
        Assert.Equal(new Color(255, 0, 0, 64), tokens[1].Style.Color); // tag alpha times the base alpha
        Assert.Equal(20f, tokens[2].Style.Size);
        Assert.Equal("shop", "<b><i>A</i></b><color=#ff000080>B</color><size=200%>C</size><link=shop>D</link>E".Substring(tokens[3].Style.LinkStart, tokens[3].Style.LinkLength));
        Assert.Equal(0, tokens[4].Style.LinkLength);
        Assert.False(tokens[4].Style.Bold);
    }

    [Fact]
    public void A_closing_tag_closes_its_kind_and_what_opened_after_it()
    {
        var r = new RichReader(Rich(), "<b><color=red>x</b>y</color>z", Color.White, 10, 1, true);
        r.Next(out var x);
        r.Next(out var y);
        r.Next(out var z);
        Assert.True(x.Style.Bold);
        Assert.Equal(Color.Red, x.Style.Color);
        Assert.False(y.Style.Bold);
        Assert.Equal(Color.White, y.Style.Color); // </b> also closed the color opened inside it
        Assert.Equal(Color.White, z.Style.Color); // a stray </color> does nothing
    }

    [Fact]
    public void Measuring_counts_icons_sizes_and_bold_but_not_tags()
    {
        var rich = Rich();
        Assert.Equal(new Vector2(40, 20), Measure(rich, "ab<icon=gold>", 20));           // 10 + 10 + a 20 px square icon
        Assert.Equal(new Vector2(60, 20), Measure(rich, "<icon=wide><icon=gold>", 20)); // a 2:1 icon is 40 wide
        Assert.Equal(new Vector2(30, 40), Measure(rich, "<size=40>A</size>b", 20));       // a bigger item makes the line taller
        Assert.Equal(new Vector2(15, 10), Measure(rich, "<size=50%>abc</size>", 20)); // a line is as tall as its items
        Assert.Equal(new Vector2(22, 20), Measure(rich, "<b>ab</b>", 20));               // faux bold adds its offset
        Assert.Equal(new Vector2(10, 40), Measure(rich, "a\n<color=red>b</color>", 20));
        Assert.Equal(Vector2.Zero, Measure(rich, "<b></b>", 20));
        Assert.Equal(new Vector2(10, 20), Measure(rich, "<<", 20));
        Assert.Equal(new Vector2(10, 20), Measure(rich, "a\n", 20)); // a trailing newline adds no line

        rich.SetFontVariants(default, bold: Font.FromAssetId(9));
        Assert.Equal(new Vector2(20, 20), Measure(rich, "<b>ab</b>", 20)); // a real bold font: no faux offset
    }

    [Fact]
    public void Wrapping_breaks_at_spaces_around_tags_and_icons()
    {
        var rich = Rich();
        // 5 px per char at size 10: "aaaa bbbb" is 45 wide.
        Assert.Equal(new Vector2(45, 10), Measure(rich, "aaaa bbbb", 10, 50));
        Assert.Equal(new Vector2(20, 20), Measure(rich, "aaaa bbbb", 10, 30));
        Assert.Equal(new Vector2(21, 20), Measure(rich, "<b>a</b>aaa <color=red>bbbb</color>", 10, 30)); // faux bold a: 6
        Assert.Equal(new Vector2(20, 40), Measure(rich, "<icon=gold>aa bb <size=20>cc</size>", 10, 22)); // icon+aa | bb | cc (20 tall)
        Assert.Equal(new Vector2(15, 20), Measure(rich, "abcdef", 10, 15));                // one long word: a hard break

        var r = new RichReader(rich, "aaaa <b>bbbb</b>", Color.White, 10, 1, true);
        Assert.True(RichLayout.NextLine(Metrics, ref r, 30, default, out var first));
        Assert.True(RichLayout.NextLine(Metrics, ref r, 30, default, out var second));
        Assert.False(RichLayout.NextLine(Metrics, ref r, 30, default, out _));
        Assert.Equal((4, 4), (first.Items, second.Items));
        var e = second.Start;
        e.Next(out var b);
        Assert.True(b.Style.Bold); // the second line starts inside the <b> it opened
    }

    [Fact]
    public void Size_to_text_measures_markup_as_drawn()
    {
        var rich = Rich();
        var measure = new MarkupMeasure(rich);
        using var t = AnchorApp(out var canvas, measure: measure);
        var label = t.World.CreateEntity(UiRect.TopLeft(Vector2.Zero, new Vector2(5, 5)),
            new UiText("<size=40>A</size>b<icon=gold>", 20) { Markup = true, SizeToText = true });
        var plain = t.World.CreateEntity(UiRect.TopLeft(Vector2.Zero, new Vector2(5, 5)),
            new UiText("<b>x</b>", 20) { SizeToText = true });
        canvas.AddChild(label);
        canvas.AddChild(plain);
        t.Step();
        Assert.Equal(new Rect(0, 0, 50, 40), label.Get<UiComputedRect>().Rect); // 20 + 10 + 20 wide, 40 tall
        Assert.Equal(new Rect(0, 0, 80, 20), plain.Get<UiComputedRect>().Rect); // markup off: 8 characters as written
    }

    private sealed class MarkupMeasure(RichText rich) : IUiTextMeasure
    {
        public Vector2 Measure(Font font, string text, float size) => new(text.Length * size * 0.5f, size);
        public Vector2 MeasureMarkup(Font font, string text, float size, float unitScale) =>
            RichLayout.Measure(rich, Metrics, text, font, size, unitScale, float.PositiveInfinity);
    }

    [Fact]
    public void Glyphs_for_a_string_table_skip_markup_and_include_ascii()
    {
        var table = new StringTable("ru").Set("a", "<b>Привет</b> <icon=gold>").Set("b", "мир");
        var ranges = UnicodeRanges.FromStringTables([table]);
        bool Has(int cp) => ranges.Any(r => r.Contains(cp));
        Assert.True(Has('П') && Has('м') && Has('A') && Has('~'));
        Assert.False(Has('Ж'));
    }

    [Fact]
    public void Link_hits_respect_what_is_drawn_on_top_and_clipping()
    {
        using var t = AnchorApp(out var canvas);
        var text = t.World.CreateEntity(UiRect.Center(new Vector2(10, 10)));
        var links = new UiLinkHits();
        links.Begin(text, node: 3, clip: new Rect(0, 0, 100, 100));
        links.SetSource("<link=shop>Buy</link>");
        links.Add(new Rect(10, 10, 40, 20), 6, 4);
        Assert.Equal(0, links.HitTest(new Vector2(20, 20), top: 2));  // the text is above the topmost hit element
        Assert.Equal(-1, links.HitTest(new Vector2(20, 20), top: 5)); // something drawn later covers it
        Assert.Equal(-1, links.HitTest(new Vector2(60, 20), top: -1)); // outside the link
        links.Hovered = 0;
        Assert.True(links.TryGetHovered(out var hit));
        Assert.Equal("shop", hit.Source!.Substring(hit.Start, hit.Length));
        links.Clear();
        Assert.False(links.TryGetHovered(out _));
    }

    // ---------------------------------------------------------------- slot grids

    private static TestApp GridApp(out Entity a, out Entity b, out UiSlotGridData dataA, out UiSlotGridData dataB)
    {
        Entity ga = default, gb = default;
        var da = new UiSlotGridData(6);
        var db = new UiSlotGridData(4);
        var t = TestApp.Create(app =>
        {
            var window = new Window("t", 800, 600);
            var assets = app.Resources.Get<Yeti.Assets.AssetServer>();
            app.Resources.Insert(window);
            app.Resources.Insert(new Textures(window, assets));
            app.Resources.Insert(new Fonts(window, assets));
            app.AddPlugin(new UiPlugin());
            var canvas = app.World.CreateEntity(new UiCanvas { Mode = UiScaleMode.ConstantPixel });
            var gridA = new UiSlotGrid(3, 2, slotSize: 50, spacing: 10);
            var gridB = new UiSlotGrid(2, 2, slotSize: 50, spacing: 10);
            ga = app.World.CreateEntity(UiRect.TopLeft(new Vector2(100, 100), gridA.Size), gridA);
            gb = app.World.CreateEntity(UiRect.TopLeft(new Vector2(400, 100), gridB.Size), gridB);
            canvas.AddChild(ga);
            canvas.AddChild(gb);
            var grids = app.Resources.Get<UiSlotGrids>();
            grids.SetSource(ga, da);
            grids.SetSource(gb, db);
        });
        da.Set(0, new UiSlotContent(Texture.FromAssetId(1), 5, "<b>Sword</b>"));
        a = ga;
        b = gb;
        dataA = da;
        dataB = db;
        t.Step();
        return t;
    }

    private static UiSlotEvent Single(UiSlotGrids grids, UiSlotEventKind kind)
    {
        var found = default(UiSlotEvent);
        var n = 0;
        foreach (var e in grids.Events)
            if (e.Kind == kind)
            {
                found = e;
                n++;
            }
        Assert.Equal(1, n);
        return found;
    }

    [Fact]
    public void A_mouse_drag_reports_drag_start_then_drop_on_the_slot_under_the_pointer()
    {
        using var t = GridApp(out var a, out var b, out _, out _);
        var grids = t.Get<UiSlotGrids>();
        t.Input.MoveMouse(new Vector2(125, 125)); // slot 0 of A
        t.Step();
        Assert.Equal((a, 0), (grids.HoveredGrid, grids.HoveredSlot));
        t.Input.Press(MouseButton.Left);
        t.Step();
        Assert.False(grids.IsDragging); // not past the threshold yet
        t.Input.MoveMouse(new Vector2(185, 185)); // slot 4 of A
        t.Step();
        var start = Single(grids, UiSlotEventKind.DragStart);
        Assert.Equal((a, 0, false), (start.Grid, start.Slot, start.FromGamepad));
        Assert.True(grids.IsDragging);
        Assert.True(t.Get<InputDevices>().MouseCapturedByUI);
        t.Input.MoveMouse(new Vector2(485, 125)); // slot 1 of B
        t.Step();
        t.Input.Release(MouseButton.Left);
        t.Step();
        var drop = Single(grids, UiSlotEventKind.Drop);
        Assert.Equal((a, 0, b, 1), (drop.Grid, drop.Slot, drop.TargetGrid, drop.TargetSlot));
        Assert.False(grids.IsDragging);
    }

    [Fact]
    public void A_click_reports_clicked_and_a_right_click_cancels_a_drag_and_dropping_outside_has_no_target()
    {
        using var t = GridApp(out var a, out _, out _, out _);
        var grids = t.Get<UiSlotGrids>();
        t.Input.MoveMouse(new Vector2(185, 125)); // slot 1
        t.Step();
        t.Input.Press(MouseButton.Left);
        t.Step();
        t.Input.Release(MouseButton.Left);
        t.Step();
        Assert.Equal((a, 1, 0), (Single(grids, UiSlotEventKind.Clicked).Grid, Single(grids, UiSlotEventKind.Clicked).Slot, Single(grids, UiSlotEventKind.Clicked).Button));

        t.Input.MoveMouse(new Vector2(125, 125)).Press(MouseButton.Left);
        t.Step();
        t.Input.MoveMouse(new Vector2(140, 140));
        t.Step();
        Assert.True(grids.IsDragging);
        t.Input.Press(MouseButton.Right);
        t.Step();
        Single(grids, UiSlotEventKind.Cancel);
        t.Input.Release(MouseButton.Right).Release(MouseButton.Left);
        t.Step();
        Assert.Empty(grids.Events.ToArray()); // releasing after a cancel reports nothing

        t.Input.MoveMouse(new Vector2(125, 125)).Press(MouseButton.Left);
        t.Step();
        t.Input.MoveMouse(new Vector2(700, 500));
        t.Step();
        t.Input.Release(MouseButton.Left);
        t.Step();
        var drop = Single(grids, UiSlotEventKind.Drop);
        Assert.Equal((default(Entity), -1), (drop.TargetGrid, drop.TargetSlot));
    }

    private static void Pad(TestApp t, GamepadButton button)
    {
        t.Input.Press(button);
        t.Step();
        t.Input.Release(button);
        t.Step();
    }

    [Fact]
    public void A_gamepad_picks_up_moves_across_slots_and_grids_places_and_cancels()
    {
        using var t = GridApp(out var a, out var b, out var dataA, out var dataB);
        var grids = t.Get<UiSlotGrids>();
        var focus = t.Get<UiFocus>();
        var events = t.Get<UiEvents>();

        t.Input.Press(GamepadButton.RightFaceDown); // focuses grid A and picks up its slot 0
        t.Step();
        Assert.Equal(a, focus.Focused);
        var start = Single(grids, UiSlotEventKind.DragStart);
        Assert.True(start.FromGamepad && start.Slot == 0);
        t.Input.Release(GamepadButton.RightFaceDown);
        t.Step();

        Pad(t, GamepadButton.LeftFaceRight);
        Assert.Equal((a, 1), (focus.Focused, grids.GetSelected(a))); // moved inside the grid
        Pad(t, GamepadButton.LeftFaceRight);
        Assert.Equal(2, grids.GetSelected(a));
        Pad(t, GamepadButton.LeftFaceRight); // past the edge: into grid B, on its nearest slot
        Assert.Equal((b, 0), (focus.Focused, grids.GetSelected(b)));
        Pad(t, GamepadButton.LeftFaceDown);
        Assert.Equal(2, grids.GetSelected(b));

        t.Input.Press(GamepadButton.RightFaceDown); // place
        t.Step();
        var drop = Single(grids, UiSlotEventKind.Drop);
        Assert.Equal((a, 0, b, 2, true), (drop.Grid, drop.Slot, drop.TargetGrid, drop.TargetSlot, drop.FromGamepad));
        UiSlotGridData.Swap(dataA, drop.Slot, dataB, drop.TargetSlot); // the game moves the item
        t.Input.Release(GamepadButton.RightFaceDown);
        t.Step();

        Pad(t, GamepadButton.LeftFaceUp);
        t.Input.Press(GamepadButton.RightFaceDown); // B slot 0 is empty: a click, not a pick-up
        t.Step();
        Assert.Equal(0, Single(grids, UiSlotEventKind.Clicked).Slot);
        t.Input.Release(GamepadButton.RightFaceDown);
        t.Step();
        Pad(t, GamepadButton.LeftFaceDown);
        t.Input.Press(GamepadButton.RightFaceDown); // pick up again from B slot 2
        t.Step();
        Assert.Equal(2, Single(grids, UiSlotEventKind.DragStart).Slot);
        t.Input.Release(GamepadButton.RightFaceDown);
        t.Step();
        t.Input.Press(GamepadButton.RightFaceRight); // B: cancel the carry, not the menu
        t.Step();
        Single(grids, UiSlotEventKind.Cancel);
        Assert.False(events.Cancel);
        Assert.False(grids.IsDragging);
    }

    [Fact]
    public void Multi_cell_items_cover_their_cells_for_hover_and_navigation()
    {
        using var t = GridApp(out var a, out _, out var dataA, out _);
        ref var g = ref a.Get<UiSlotGrid>();
        g.MultiCell = true;
        var big = new UiSlotContent(Texture.FromAssetId(2)) { Width = 2, Height = 2 };
        dataA.Clear(0);
        dataA.Set(0, big);
        var grids = t.Get<UiSlotGrids>();
        t.Input.MoveMouse(new Vector2(185, 185)); // cell 4, covered by the item at slot 0
        t.Step();
        Assert.Equal(0, grids.HoveredSlot);

        grids.Select(a, 0);
        Assert.True(grids.Navigate(a, new Vector2(1, 0)));
        Assert.Equal(2, grids.GetSelected(a)); // skipped cell 1, inside the same item
        Assert.False(grids.Navigate(a, new Vector2(1, 0))); // at the edge
    }

    // ---------------------------------------------------------------- localized UI text

    [Fact]
    public void Ui_text_with_a_key_follows_the_locale()
    {
        var loc = new Localizer();
        loc.AddTable(new StringTable("en").Set("menu.play", "Play"));
        loc.AddTable(new StringTable("de").Set("menu.play", "Spielen"));
        using var t = AnchorApp(out var canvas, localizer: loc);
        var label = t.World.CreateEntity(UiRect.Center(new Vector2(100, 20)), new UiText("", 20) { Key = "menu.play" });
        var fixedText = t.World.CreateEntity(UiRect.Center(new Vector2(100, 20)), new UiText("As written", 20));
        canvas.AddChild(label);
        canvas.AddChild(fixedText);
        t.Step();
        Assert.Equal("Play", label.Get<UiText>().Text);
        loc.SetLocale("de");
        t.Step();
        Assert.Equal("Spielen", label.Get<UiText>().Text);
        Assert.Equal("As written", fixedText.Get<UiText>().Text);
    }
}
