using System.Numerics;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>Window-free logic of the graphics API: camera math, render sorting, sprite sheets and animation.</summary>
public class GraphicsLogicTests
{
    // ---------- cameras ----------

    private static Matrix4x4 CameraMatrix(Vector2 position, float rotation) =>
        new Transform2D(position, rotation).ToMatrix();

    public static TheoryData<float, float, float, float> CameraCases => new()
    {
        // x, y, rotation, zoom
        { 0, 0, 0, 1 },
        { 150, -40, 0, 2.5f },
        { -320, 75, 0.7f, 1 },
        { 12, 900, -2.1f, 0.4f },
    };

    [Theory, MemberData(nameof(CameraCases))]
    public void Camera_screen_world_round_trip(float x, float y, float rotation, float zoom)
    {
        var camera = new Camera2D { Zoom = zoom, Offset = new Vector2(100, 60) };
        var view = CameraView.From(default, camera, CameraMatrix(new Vector2(x, y), rotation), 800, 600);

        foreach (var world in new[] { Vector2.Zero, new Vector2(x, y), new Vector2(x + 37, y - 81), new Vector2(-1000, 1000) })
        {
            var back = view.ScreenToWorld(view.WorldToScreen(world));
            Assert.Equal(world.X, back.X, 1e-2f);
            Assert.Equal(world.Y, back.Y, 1e-2f);
        }
        // The camera's position appears at its offset.
        var center = view.WorldToScreen(new Vector2(x, y));
        Assert.Equal(100f, center.X, 1e-3f);
        Assert.Equal(60f, center.Y, 1e-3f);
    }

    [Fact]
    public void Camera_zoom_rotation_and_default_offset()
    {
        // No offset: the camera centers in its viewport (the right half of 800 x 600).
        var camera = new Camera2D { Zoom = 2, Viewport = new Rect(0.5f, 0, 0.5f, 1) };
        var view = CameraView.From(default, camera, CameraMatrix(new Vector2(10, 20), MathF.PI / 2), 800, 600);
        Assert.Equal((400, 0, 400, 600), (view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight));
        Assert.False(view.FullWindow);
        Assert.Equal(new Vector2(600, 300), view.WorldToScreen(new Vector2(10, 20)));

        // The camera is turned 90° clockwise, so the world turns 90° counter-clockwise on screen:
        // a point 5 px right of the camera shows 10 px (zoom 2) above the center.
        var s = view.WorldToScreen(new Vector2(15, 20));
        Assert.Equal(600f, s.X, 1e-3f);
        Assert.Equal(290f, s.Y, 1e-3f);
    }

    [Fact]
    public void Camera_world_bounds_cover_a_rotated_view()
    {
        var view = CameraView.From(default, new Camera2D(), CameraMatrix(Vector2.Zero, MathF.PI / 4), 200, 100);
        view.WorldBounds(out var min, out var max);
        // A 200 x 100 view rotated 45° spans (200 + 100) / sqrt(2) in both axes.
        var half = 150f / MathF.Sqrt(2);
        Assert.Equal(-half, min.X, 1e-2f);
        Assert.Equal(half, max.X, 1e-2f);
        Assert.Equal(-half, min.Y, 1e-2f);
        Assert.Equal(half, max.Y, 1e-2f);
    }

    [Fact]
    public void Screen_view_is_identity()
    {
        var view = CameraView.Screen(640, 480);
        Assert.True(view.FullWindow);
        Assert.Equal(new Vector2(3, 4), view.WorldToScreen(new Vector2(3, 4)));
        Assert.Equal(new Vector2(3, 4), view.ScreenToWorld(new Vector2(3, 4)));
    }

    // ---------- render sort ----------

    [Fact]
    public void Sort_key_orders_layer_then_order_then_batch()
    {
        var queue = new RenderQueue();
        // Added in reverse of the expected draw order; payload = expected position.
        queue.Add(kind: 1, payload: 7, new DrawOrder(3, -100), batch: 0, default, default);
        queue.Add(kind: 0, payload: 6, new DrawOrder(2, 5), batch: 0, default, default);
        queue.Add(kind: 2, payload: 5, new DrawOrder(2, 0.5f), batch: 0, default, default);
        queue.Add(kind: 1, payload: 4, new DrawOrder(2, 0.5f), batch: 9, default, default);
        queue.Add(kind: 1, payload: 3, new DrawOrder(2, 0.5f), batch: 2, default, default);
        queue.Add(kind: 0, payload: 2, new DrawOrder(2, -0.5f), batch: 99, default, default);
        queue.Add(kind: 0, payload: 1, new DrawOrder(2, float.NegativeInfinity), batch: 0, default, default);
        queue.Add(kind: 3, payload: 0, new DrawOrder(-5, 1e9f), batch: 0, default, default); // layer clamps to 0

        var items = queue.Items.ToArray();
        items.AsSpan().Sort(new RenderItemComparer());
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], items.Select(i => i.Payload));
        Assert.Equal(1u, items[0].LayerBit);
    }

    [Fact]
    public void Sort_is_stable_for_equal_keys_and_signed_zero()
    {
        var queue = new RenderQueue();
        for (var i = 0; i < 300; i++) // grows past the initial capacity
            queue.Add(kind: 1, payload: i, new DrawOrder(0, i % 2 == 0 ? 0f : -0f), batch: 4, default, default);
        var items = queue.Items.ToArray();
        items.AsSpan().Sort(new RenderItemComparer());
        Assert.Equal(Enumerable.Range(0, 300), items.Select(i => i.Payload));

        Assert.Equal(RenderQueue.MakeSortKey(0, 0f, 0), RenderQueue.MakeSortKey(0, -0f, 0));
        Assert.Equal(RenderQueue.MakeSortKey(0, 0f, 0), RenderQueue.MakeSortKey(0, float.NaN, 0));
        Assert.True(RenderQueue.MakeSortKey(0, -1f, 0) < RenderQueue.MakeSortKey(0, -0.5f, 0));
        Assert.True(RenderQueue.MakeSortKey(0, float.MaxValue, 0x7FFFFFF) < RenderQueue.MakeSortKey(1, float.MinValue, 0));
    }

    [Fact]
    public void Default_draw_order_is_layer_zero_order_zero()
    {
        var d = default(DrawOrder);
        Assert.Equal((0, 0f), (d.Layer, d.Order));
    }

    // ---------- sprite sheets ----------

    [Fact]
    public void Sprite_sheet_frame_math()
    {
        // 2 px margin, 1 px spacing, 16 x 8 frames: 2 + 4*16 + 3*1 + 2 = 71 wide, 2 + 3*8 + 2*1 + 2 = 30 tall.
        var sheet = new SpriteSheet(new Texture(1, 71, 30), 16, 8, spacing: 1, margin: 2);
        Assert.Equal((4, 3, 12), (sheet.Columns, sheet.Rows, sheet.FrameCount));
        Assert.Equal(new Rect(2, 2, 16, 8), sheet.Frame(0));
        Assert.Equal(new Rect(53, 2, 16, 8), sheet.Frame(3));
        Assert.Equal(new Rect(19, 11, 16, 8), sheet.Frame(5));
        Assert.Equal(sheet.Frame(5), sheet.Frame(1, 1));
        Assert.Equal(new Rect(53, 20, 16, 8), sheet.Frame(11));
        Assert.Throws<ArgumentOutOfRangeException>(() => sheet.Frame(12));
        Assert.Throws<ArgumentOutOfRangeException>(() => sheet.Frame(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => sheet.Frame(4, 0));

        var sprite = sheet.Sprite(5);
        Assert.Equal(sheet.Frame(5), sprite.Source);
        Assert.Equal(new Vector2(0.5f, 0.5f), sprite.Pivot);

        // A partial trailing frame doesn't count.
        Assert.Equal(2, new SpriteSheet(new Texture(1, 40, 16), 16, 16).Columns);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpriteSheet(new Texture(1, 40, 16), 0, 16));
    }

    // ---------- animation ----------

    private static (App App, Entity Entity, SpriteAnimations Clips) AnimationApp(bool loop, out SpriteClip clip)
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var clips = new SpriteAnimations();
        Rect[] frames = [new(0, 0, 1, 1), new(1, 0, 1, 1), new(2, 0, 1, 1), new(3, 0, 1, 1)];
        clip = clips.Add(frames, fps: 10, loop); // 0.4 s
        app.AddSystem(Phase.Update, new SpriteAnimationSystem(clips));
        var e = app.World.CreateEntity(new Sprite(), new SpriteAnimator(clip));
        app.Startup();
        return (app, e, clips);
    }

    [Fact]
    public void Animator_advances_and_loops()
    {
        var (app, e, clips) = AnimationApp(loop: true, out var clip);
        Assert.Equal(0.4f, clips.Duration(clip), 1e-6f);

        app.Update(0.05);
        Assert.Equal(0, e.Get<SpriteAnimator>().Frame);
        Assert.Equal(new Rect(0, 0, 1, 1), e.Get<Sprite>().Source);
        app.Update(0.1); // t = 0.15
        Assert.Equal(1, e.Get<SpriteAnimator>().Frame);
        Assert.Equal(new Rect(1, 0, 1, 1), e.Get<Sprite>().Source);
        app.Update(0.2); // t = 0.35
        Assert.Equal(3, e.Get<SpriteAnimator>().Frame);
        app.Update(0.1); // t = 0.45 -> wraps to 0.05
        var a = e.Get<SpriteAnimator>();
        Assert.Equal(0, a.Frame);
        Assert.Equal(0.05f, a.Time, 1e-4f);
        Assert.True(a.Playing);
        Assert.False(a.Finished);
    }

    [Fact]
    public void Animator_stops_and_finishes_a_one_shot_clip()
    {
        var (app, e, _) = AnimationApp(loop: false, out var clip);
        app.Update(0.25);
        app.Update(0.25); // t = 0.5 > 0.4
        var a = e.Get<SpriteAnimator>();
        Assert.True(a.Finished);
        Assert.False(a.Playing);
        Assert.Equal(3, a.Frame); // holds the last frame
        Assert.Equal(new Rect(3, 0, 1, 1), e.Get<Sprite>().Source);

        e.Get<SpriteAnimator>().Play(clip, restart: true);
        Assert.False(e.Get<SpriteAnimator>().Finished);
        app.Update(0.05);
        Assert.Equal(0, e.Get<SpriteAnimator>().Frame);
        Assert.True(e.Get<SpriteAnimator>().Playing);
    }

    [Fact]
    public void Animator_plays_backwards_and_pauses()
    {
        var (app, e, _) = AnimationApp(loop: true, out _);
        e.Get<SpriteAnimator>().Speed = -1;
        app.Update(0.1); // t = -0.1 -> 0.3
        Assert.Equal(3, e.Get<SpriteAnimator>().Frame);

        e.Get<SpriteAnimator>().Playing = false;
        app.Update(0.2);
        Assert.Equal(3, e.Get<SpriteAnimator>().Frame);
        Assert.Equal(0.3f, e.Get<SpriteAnimator>().Time, 1e-4f);
    }

    [Fact]
    public void Sprite_animations_reject_bad_clips()
    {
        var clips = new SpriteAnimations();
        Assert.Throws<ArgumentException>(() => clips.Add(ReadOnlySpan<Rect>.Empty, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => clips.Add([Rect.Unit], 0));
        Assert.Throws<ArgumentException>(() => clips.FrameCount(default));
    }
}
