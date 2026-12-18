using System.Numerics;
using Rectangle = Raylib_cs.Rectangle;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// M15 rendering polish without a window: 3D draw commands on layers, per-camera light selection, and tile layers that
/// follow their entity's rotation.
/// </summary>
public class RenderPolishTests
{
    // ---------------------------------------------------------------- Draw 3D layers

    private static Draw NewDraw()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin()); // building opens no window
        return app.Resources.Get<Draw>();
    }

    [Fact]
    public void Draw_3D_commands_are_drawn_only_through_cameras_whose_mask_has_their_layer()
    {
        var draw = NewDraw();
        draw.Box(Vector3.Zero, Vector3.One, Color.White);                // layer 0 (the default)
        draw.Line3D(Vector3.Zero, Vector3.One, Color.White, layer: 3);
        draw.SphereWire(Vector3.Zero, 1, Color.White, layer: 31);
        draw.Grid(layer: 31);
        draw.Ray(Vector3.Zero, Vector3.UnitX, Color.White, layer: 0);
        // Out of range throws (it used to clamp), and records nothing.
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Grid(layer: 32));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Ray(Vector3.Zero, Vector3.UnitX, Color.White, layer: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Box(Vector3.Zero, Vector3.One, Color.White, layer: int.MinValue));

        Assert.Equal(5, draw.Count3D);
        var everything = uint.MaxValue;
        var onlyThree = 1u << 3;
        for (var i = 0; i < draw.Count3D; i++) Assert.True(draw.Visible3D(i, everything));
        Assert.Equal([false, true, false, false, false], Enumerable.Range(0, 5).Select(i => draw.Visible3D(i, onlyThree)));
        Assert.Equal([true, false, false, false, true], Enumerable.Range(0, 5).Select(i => draw.Visible3D(i, 1u)));
        Assert.Equal([false, false, true, true, false], Enumerable.Range(0, 5).Select(i => draw.Visible3D(i, 1u << 31)));
        Assert.All(Enumerable.Range(0, 5), i => Assert.False(draw.Visible3D(i, 0u))); // default(Camera3D) draws nothing
    }

    // ---------------------------------------------------------------- light selection

    private static Frustum LookDownMinusZ()
    {
        var view = CameraView.From3D(default, new Camera3D { Near = 0.5f, Far = 100f }, Matrix4x4.Identity, 800, 600);
        return Frustum.From(view.ViewProjection);
    }

    private static LightData Point(Vector3 at, float intensity, float range) => new() { Position = at, Intensity = intensity, Range = range };

    [Fact]
    public void Light_selection_keeps_the_strongest_lights_in_view_best_first()
    {
        LightData[] all =
        [
            Point(new Vector3(0, 0, -5), 1f, 5f),     // 0: near, medium
            Point(new Vector3(0, 0, 50), 100f, 5f),   // 1: behind the camera, out of view: never picked
            Point(new Vector3(0, 0, -40), 1f, 5f),    // 2: far, weak
            Point(new Vector3(2, 0, -8), 4f, 10f),    // 3: strongest in view
            Point(new Vector3(0, 0, 3), 2f, 6f),      // 4: behind, but its range reaches into view
        ];
        Span<int> picked = stackalloc int[3];
        Span<float> scores = stackalloc float[3];
        var count = LightSelection.Select(all, LookDownMinusZ(), Vector3.Zero, picked, scores);

        Assert.Equal(3, count);
        Assert.Equal([3, 4, 0], picked.ToArray());
        Assert.True(scores[0] >= scores[1] && scores[1] >= scores[2]);
        Assert.Equal(LightSelection.Score(all[3], Vector3.Zero), scores[0]);
    }

    [Fact]
    public void Light_selection_handles_no_room_fewer_lights_and_ties_in_gather_order()
    {
        LightData[] all = [Point(new Vector3(0, 0, -5), 1f, 5f), Point(new Vector3(0, 0, -5), 1f, 5f)];
        Span<int> picked = stackalloc int[4];
        Span<float> scores = stackalloc float[4];
        Assert.Equal(0, LightSelection.Select(all, LookDownMinusZ(), Vector3.Zero, picked[..0], scores[..0]));
        Assert.Equal(2, LightSelection.Select(all, LookDownMinusZ(), Vector3.Zero, picked, scores));
        Assert.Equal([0, 1], picked[..2].ToArray()); // equal scores keep gather order
        Assert.Equal(0, LightSelection.Select([], LookDownMinusZ(), Vector3.Zero, picked, scores));
    }

    [Fact]
    public void Spot_cones_are_sanitized_for_the_shader()
    {
        var cone = LightSelection.SpotCone(10f, 30f);
        Assert.Equal(MathF.Cos(10f * MathF.PI / 180f), cone.X, 1e-5f);
        Assert.Equal(MathF.Cos(30f * MathF.PI / 180f), cone.Y, 1e-5f);

        var fallback = LightSelection.SpotCone(float.NaN, float.PositiveInfinity); // inner 0, outer 30
        Assert.Equal(1f, fallback.X, 1e-5f);
        Assert.Equal(MathF.Cos(30f * MathF.PI / 180f), fallback.Y, 1e-5f);

        var clamped = LightSelection.SpotCone(120f, 120f); // outer to 89, inner to outer, then kept apart
        Assert.Equal(MathF.Cos(89f * MathF.PI / 180f), clamped.Y, 1e-5f);
        Assert.True(clamped.X - clamped.Y >= 1e-4f - 1e-7f);
    }

    // ---------------------------------------------------------------- rotated tile layers

    private static readonly Vector2 Cell = new(16, 16);
    private static readonly Rectangle Tile = new(0, 0, 16, 16);

    [Fact]
    public void An_unrotated_layer_places_tiles_exactly_as_before()
    {
        var position = new Vector2(100, 50);
        var scale = new Vector2(2, 3);
        var fast = TileLayerKind.Place(Tile, true, false, true, new Vector2(1, -2), position, scale, 4, 7, Cell);
        var transform = TileLayerTransform.From(new Transform2D { Position = position, Scale = scale }.ToMatrix());
        Assert.False(transform.Rotated);
        Assert.Equal(fast, TileLayerKind.Place(Tile, true, false, true, new Vector2(1, -2), transform, 4, 7, Cell));
    }

    [Fact]
    public void A_rotated_layer_turns_each_tile_about_the_layer_origin()
    {
        var position = new Vector2(100, 50);
        var m = new Transform2D { Position = position, Rotation = MathF.PI / 2, Scale = new Vector2(2) }.ToMatrix();
        var transform = TileLayerTransform.From(m);
        Assert.True(transform.Rotated);
        Assert.Equal(90f, transform.Degrees, 1e-3f);

        var p = TileLayerKind.Place(Tile, false, false, false, Vector2.Zero, transform, 1, 0, Cell);
        // Cell (1, 0)'s center is (24, 8) in the layer; scaled by 2 and turned 90 degrees (x -> y, y -> -x).
        var expected = Vector2.Transform(new Vector2(24, 8), m);
        Assert.Equal(expected.X, p.Dest.X, 1e-3f);
        Assert.Equal(expected.Y, p.Dest.Y, 1e-3f);
        Assert.Equal(90f, p.Rotation, 1e-3f);
        Assert.Equal(new Vector2(32, 32), new Vector2(p.Dest.Width, p.Dest.Height)); // the size stays pre-rotation

        // A diagonal flip's own 90 degrees adds to the layer's.
        Assert.Equal(180f, TileLayerKind.Place(Tile, false, false, true, Vector2.Zero, transform, 0, 0, Cell).Rotation, 1e-3f);
    }

    [Fact]
    public void Rotated_layers_cull_against_the_view_turned_into_the_layer()
    {
        // A 10 x 10 layer at the origin turned 90 degrees: it covers x -160..0, y 0..160 in the world.
        var transform = new TileLayerTransform(Vector2.Zero, Vector2.One, 90f);
        transform.Bounds(Vector2.Zero, new Vector2(160, 160), out var min, out var max);
        Assert.Equal(-160f, min.X, 1e-3f);
        Assert.Equal(0f, min.Y, 1e-3f);
        Assert.Equal(0f, max.X, 1e-3f);
        Assert.Equal(160f, max.Y, 1e-3f);

        // A view over world x -48..-16, y 16..48 sees layer cells x 1..3 (from world y) and y 1..3 (from -world x).
        Assert.True(transform.TryVisibleCells(new Vector2(-48, 16), new Vector2(-16, 48), Cell, Vector2.Zero, out var lo, out var hi));
        Assert.Equal(new Vector2(1, 1), Round(lo));
        Assert.Equal(new Vector2(3, 3), Round(hi));

        // The unrotated fast path is the old math.
        var plain = new TileLayerTransform(new Vector2(10, 20), new Vector2(2), 0f);
        Assert.True(plain.TryVisibleCells(new Vector2(10, 20), new Vector2(74, 84), Cell, new Vector2(1), out lo, out hi));
        Assert.Equal(new Vector2(-1, -1), lo);
        Assert.Equal(new Vector2(3, 3), hi);
        Assert.False(new TileLayerTransform(Vector2.Zero, Vector2.Zero, 0f).TryVisibleCells(Vector2.Zero, Vector2.One, Cell, Vector2.Zero, out _, out _));
    }

    [Fact]
    public void A_native_map_layer_offset_follows_the_entity_rotation()
    {
        var entity = new TileLayerTransform(new Vector2(100, 0), new Vector2(2), 90f);
        var layer = TileMap2DKind.LayerTransform(entity, new Vector2(8, 0), new Yeti.Tilemaps.TileCoord(1, 0), Cell);
        // Offset (8 + 16, 0) * 2 = (48, 0), turned 90 degrees: (0, 48).
        Assert.Equal(100f, layer.Position.X, 1e-3f);
        Assert.Equal(48f, layer.Position.Y, 1e-3f);
        Assert.Equal(90f, layer.Degrees);
    }

    private static Vector2 Round(Vector2 v) => new(MathF.Round(v.X), MathF.Round(v.Y));
}
