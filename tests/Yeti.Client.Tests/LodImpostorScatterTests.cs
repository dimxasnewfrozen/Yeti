using System.Numerics;
using System.Text;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// Window-free M18 logic: the LOD metric, selection with hysteresis, the dither crossfade, shadow levels, batching by the
/// chosen level, impostor view selection and atlas UVs, per-instance scatter culling, the glTF extras, and that LOD
/// selection and scatter culling allocate nothing.
/// </summary>
public class LodImpostorScatterTests
{
    // ---------------------------------------------------------------- metric

    [Fact]
    public void Screen_size_is_radius_over_the_half_height_at_that_distance()
    {
        var projScale = 1f / MathF.Tan(MathF.PI / 6); // 60° vertical FOV
        // A 1 m sphere at the distance where half the view height is 1 m fills the view: 1.
        Assert.Equal(1f, LodMath.ScreenSize(1f, projScale, projScale, false), 1e-5f);
        Assert.Equal(0.5f, LodMath.ScreenSize(1f, 2 * projScale, projScale, false), 1e-5f);
        Assert.Equal(0.25f, LodMath.ScreenSize(2f, 123f, 0.125f, true), 1e-6f); // orthographic: distance doesn't matter
        // Distance thresholds become inverse distances, so "bigger means more detail" holds for both metrics.
        Assert.Equal(0.1f, LodMath.Threshold(LodMetric.Distance, 10f), 1e-6f);
        Assert.Equal(0f, LodMath.Threshold(LodMetric.Distance, 0f));
        Assert.Equal(0.02f, LodMath.Measure(LodMetric.Distance, 5f, 50f, projScale, false, 1f), 1e-6f);
        Assert.Equal(0.04f, LodMath.Measure(LodMetric.Distance, 5f, 50f, projScale, false, 2f), 1e-6f); // bias
    }

    [Fact]
    public void Raw_selection_picks_the_first_level_the_metric_clears()
    {
        ReadOnlySpan<float> t = [0.5f, 0.2f, 0.05f];
        Assert.Equal(0, LodMath.Raw(0.9f, t));
        Assert.Equal(0, LodMath.Raw(0.5f, t));
        Assert.Equal(1, LodMath.Raw(0.49f, t));
        Assert.Equal(2, LodMath.Raw(0.05f, t));
        Assert.Equal(3, LodMath.Raw(0.01f, t)); // culled
        Assert.Equal(2, LodMath.Raw(0.0001f, [0.5f, 0.2f, 0f])); // a last threshold of 0 never culls
    }

    [Fact]
    public void Hysteresis_holds_a_level_until_the_metric_is_clearly_past()
    {
        ReadOnlySpan<float> t = [0.5f, 0.2f];
        const float h = 0.1f;
        // At level 0, dropping just below 0.5 keeps level 0 until 0.45.
        Assert.Equal(0, LodMath.Select(0.46f, t, 0, h));
        Assert.Equal(1, LodMath.Select(0.44f, t, 0, h));
        // At level 1, rising just above 0.5 stays at 1 until 0.55.
        Assert.Equal(1, LodMath.Select(0.54f, t, 1, h));
        Assert.Equal(0, LodMath.Select(0.56f, t, 1, h));
        // From culled (2) back: needs 0.22 to show level 1; jumping straight past 0.55 goes to 0.
        Assert.Equal(2, LodMath.Select(0.21f, t, 2, h));
        Assert.Equal(1, LodMath.Select(0.23f, t, 2, h));
        Assert.Equal(0, LodMath.Select(0.6f, t, 2, h));
        // No previous level, or no hysteresis: raw.
        Assert.Equal(1, LodMath.Select(0.46f, t, -1, h));
        Assert.Equal(1, LodMath.Select(0.46f, t, 0, 0f));
        // A sweep down and back up switches once each way, at different points.
        var level = 0;
        var switches = new List<(float S, int Level)>();
        for (var s = 0.7f; s > 0.3f; s -= 0.005f) Step(s);
        for (var s = 0.3f; s < 0.7f; s += 0.005f) Step(s);
        Assert.Equal(2, switches.Count);
        Assert.True(switches[0].S < 0.45f + 1e-3f && switches[0].Level == 1);
        Assert.True(switches[1].S > 0.55f - 1e-3f && switches[1].Level == 0);

        void Step(float s)
        {
            var next = LodMath.Select(s, [0.5f, 0.2f], level, h);
            if (next != level) switches.Add((s, next));
            level = next;
        }
    }

    [Fact]
    public void The_crossfade_band_blends_into_the_next_level_over_the_band_above_each_threshold()
    {
        ReadOnlySpan<float> t = [0.5f, 0.2f];
        Assert.Equal(0f, LodMath.Fade(0.6f, t, 0, 0.1f)); // above 0.55: no fade
        Assert.Equal(0.5f, LodMath.Fade(0.525f, t, 0, 0.1f), 1e-4f);
        Assert.Equal(1f, LodMath.Fade(0.5f, t, 0, 0.1f), 1e-4f);
        Assert.Equal(0f, LodMath.Fade(0.3f, t, 0, 0f)); // no band
        Assert.Equal(0f, LodMath.Fade(0.0f, [0f], 0, 0.5f)); // threshold 0: never culled, never fades

        var choice = LodChoice.Choose(0.525f, t, previous: 1, hysteresis: 0.1f, band: 0.1f, force: -1);
        Assert.Equal(0, choice.Slot); // with a band, hysteresis is ignored
        Assert.Equal(1, choice.Next);
        Assert.Equal(0.5f, choice.Fade, 1e-4f);
        var last = LodChoice.Choose(0.21f, t, -1, 0, 0.1f, -1);
        Assert.Equal(1, last.Slot);
        Assert.Equal(2, last.Next); // fading out to nothing
        Assert.Equal(1, LodChoice.Choose(0.9f, t, -1, 0, 0, force: 1).Slot);
        Assert.Equal(1, LodChoice.Choose(0.9f, t, -1, 0, 0, force: 7).Slot); // clamped to the last slot
    }

    [Fact]
    public void Fading_levels_cover_every_pixel_exactly_once()
    {
        foreach (var fade in new[] { 0f, 0.1f, 0.33f, 0.5f, 0.77f, 1f })
        {
            var choice = new LodChoice { Slot = 0, Next = 1, Fade = fade };
            var a = choice.PrimaryCode;
            var b = choice.NextCode;
            var kept = 0;
            const int side = 64;
            for (var y = 0; y < side; y++)
                for (var x = 0; x < side; x++)
                {
                    var t = LodMath.Dither(x + 0.5f, y + 0.5f); // lit.frag's threshold for this pixel (gl_FragCoord is the pixel centre)
                    var first = LodMath.Keeps(a, t);
                    var second = LodMath.Keeps(b, t);
                    Assert.True(first ^ second, $"fade {fade}, threshold {t}");
                    kept += second ? 1 : 0;
                }
            Assert.Equal(fade, kept / (float)(side * side), 0.02); // the next level takes the fade's share, evenly spread
        }
        Assert.Equal(127, new LodChoice { Fade = 0 }.PrimaryCode); // not fading: keep all
    }

    [Fact]
    public void Shadow_levels_follow_the_setting()
    {
        Assert.Equal(1, LodMath.ShadowSlot(1, 3, LodShadows.SameLevel));
        Assert.Equal(2, LodMath.ShadowSlot(1, 3, LodShadows.OneCoarser));
        Assert.Equal(2, LodMath.ShadowSlot(2, 3, LodShadows.OneCoarser)); // already the coarsest mesh
        Assert.Equal(2, LodMath.ShadowSlot(0, 3, LodShadows.Coarsest));
        Assert.Equal(3, LodMath.ShadowSlot(3, 3, LodShadows.Coarsest)); // the impostor stays the impostor
    }

    [Fact]
    public void Group_thresholds_include_the_impostor_or_stretch_the_last_level()
    {
        var group = new LodGroup { Level1 = new LodLevel(Mesh.FromAssetId(2), 0.2f), Impostor = true, ImpostorThreshold = 0.01f };
        group.Level0 = new LodLevel(Mesh.FromAssetId(1), 0.5f);
        Assert.Equal(2, group.LevelCount);
        Span<float> t = stackalloc float[LodMath.MaxSlots];
        Assert.Equal(3, LodMath.Thresholds(group, 2, impostors: true, t));
        Assert.Equal([0.5f, 0.2f, 0.01f], t[..3].ToArray());
        Assert.Equal(2, LodMath.Thresholds(group, 2, impostors: false, t));
        Assert.Equal([0.5f, 0.01f], t[..2].ToArray()); // no impostor: the last mesh reaches as far
        var distance = LodGroup.FromMeshes((Mesh.FromAssetId(1), 20f), (Mesh.FromAssetId(2), 80f));
        distance.Metric = LodMetric.Distance;
        Assert.Equal(2, LodMath.Thresholds(distance, distance.LevelCount, true, t));
        Assert.Equal(1f / 20, t[0], 1e-6f);
        Assert.Equal(1f / 80, t[1], 1e-6f);
        Assert.Equal(1, new LodGroup().LevelCount); // an empty Level0 counts: the renderer supplies it
    }

    [Fact]
    public void Hysteresis_state_is_kept_per_camera()
    {
        var states = new LodStates();
        states.Use(1);
        states.Set(5, 2, 1);
        states.Set(1000, 1, 1); // grows
        states.Use(2);
        Assert.Equal(-1, states.Get(5));
        states.Set(5, 0, 2);
        states.Use(1);
        Assert.Equal(2, states.Get(5));
        Assert.Equal(1, states.Get(1000));
        Assert.Equal(-1, states.Get(-3));
    }

    // ---------------------------------------------------------------- batching

    [Fact]
    public void Instances_batch_by_owner_and_chosen_level()
    {
        var batches = new LodBatches();
        var m = Matrix4x4.Identity;
        batches.Add(0, LodBatchType.Mesh, 10, 0, null, m, 1);
        batches.Add(0, LodBatchType.Mesh, 11, 1, null, m, 2); // another level: another batch
        batches.Add(0, LodBatchType.Mesh, 10, 0, null, m, 3); // same level as the first
        batches.Add(1, LodBatchType.Mesh, 10, 0, null, m, 4); // another material (owner)
        batches.Add(0, LodBatchType.Model, 10, 0, null, m, 5);
        Assert.Equal(4, batches.Count);
        Assert.Equal(2, batches[0].Count);
        Assert.Equal([1u, 3u], batches[0].Instances.ToArray().Select(i => i.Color));
        for (var i = 0; i < 200; i++) batches.Add(2, LodBatchType.Impostor, 7, 0, null, m, 9); // grows
        Assert.Equal(200, batches[4].Count);
        batches.Reset();
        Assert.Equal(0, batches.Count);
        batches.Add(3, LodBatchType.Mesh, 1, 0, null, m, 1);
        Assert.Equal(1, batches[0].Count); // reused, emptied
    }

    [Fact]
    public void Crossfade_codes_replace_the_tint_alpha()
    {
        var packed = LodDraw.WithCode(new Color(10, 20, 30, 255), 200);
        Assert.Equal(InstanceData.Pack(new Color(10, 20, 30, 200)), packed);
        Assert.True(LodDraw.Dominant(LodDraw.WithCode(Color.White, 127)));
        Assert.False(LodDraw.Dominant(LodDraw.WithCode(Color.White, LodMath.FadeCode(0.2f, false))));
        Assert.True(LodDraw.Dominant(LodDraw.WithCode(Color.White, LodMath.FadeCode(0.8f, true))));
    }

    // ---------------------------------------------------------------- impostors

    [Fact]
    public void Impostor_views_are_picked_by_the_angle_around_up()
    {
        Assert.Equal((0, 1, 0f), ImpostorMath.Select(new Vector3(0, 0, 5), 8)); // view 0 looks from +Z
        var (a, b, t) = ImpostorMath.Select(new Vector3(1, 0.3f, 1), 8); // 45°: exactly view 1
        Assert.Equal(1, a);
        Assert.Equal(2, b);
        Assert.Equal(0f, t, 1e-4f);
        (a, b, t) = ImpostorMath.Select(new Vector3(MathF.Sin(-0.2f), 0, MathF.Cos(-0.2f)), 8); // just left of view 0
        Assert.Equal(7, a);
        Assert.Equal(0, b);
        Assert.Equal(1f - 0.2f / (MathF.Tau / 8), t, 1e-4f);
        for (var v = 0; v < 8; v++)
        {
            var (va, _, vt) = ImpostorMath.Select(ImpostorMath.ViewDirection(v, 8) * 3f, 8);
            Assert.True(va == v && vt < 1e-4f || va == (v + 7) % 8 && vt > 0.9999f);
        }
    }

    [Fact]
    public void Atlas_tiles_and_uvs_line_up()
    {
        Assert.Equal((3, 3), ImpostorMath.Grid(8));
        Assert.Equal((4, 4), ImpostorMath.Grid(16));
        Assert.Equal((2, 2), ImpostorMath.Grid(3));
        var tile = ImpostorMath.Tile(5, 3, 3);
        Assert.Equal(new Vector4(2f / 3, 1f / 3, 1f / 3, 1f / 3), tile);
        Assert.Equal(new Vector2(2f / 3 + 0.5f / 3, 1f / 3 + 0.25f / 3), ImpostorMath.AtlasUv(5, new Vector2(0.5f, 0.25f), 3, 3, 0.01f));
        var inset = ImpostorMath.AtlasUv(0, Vector2.Zero, 3, 3, 0.01f);
        Assert.Equal(0.01f / 3, inset.X, 1e-6f); // kept off the tile's edge
        // The bake camera sees the object from its view direction, framing the bounding sphere.
        var view = ImpostorMath.BakeView(new Vector3(1, 2, 3), 2f, 2, 8); // view 2: from +X
        var clip = Vector4.Transform(Vector4.Transform(new Vector4(1, 4, 3, 1), view), ImpostorMath.BakeProjection(2f));
        Assert.Equal(0f, clip.X, 1e-4f);
        Assert.Equal(1f, clip.Y / clip.W, 1e-4f); // the top of the sphere at the top of the tile
        var side = Vector4.Transform(Vector4.Transform(new Vector4(1, 2, 1, 1), view), ImpostorMath.BakeProjection(2f));
        Assert.Equal(1f, side.X, 1e-4f); // -Z of the object is on the right, seen from +X
    }

    // ---------------------------------------------------------------- scatter culling

    private static ScatterBounds[] Prototypes() =>
    [
        new ScatterBounds { Valid = true, Center = new Vector3(0, 1, 0), Radius = 1, DrawDistanceSquared = float.PositiveInfinity, CastShadows = true },
        new ScatterBounds { Valid = true, Center = Vector3.Zero, Radius = 0.5f, DrawDistanceSquared = 20 * 20, CastShadows = false },
        default, // no geometry
    ];

    [Fact]
    public void Scatter_instances_dither_out_over_the_fade_distance()
    {
        var proto = new ScatterPrototype { DrawDistance = 100, FadeDistance = 20 };
        var bounds = new ScatterBounds { DrawDistance = proto.DrawDistance, FadeStart = ScatterFade.Start(proto.DrawDistance, proto.FadeDistance) };
        Assert.Equal(80f, bounds.FadeStart);
        Assert.Equal(0, ScatterFade.ForDistance(bounds, 50));    // before the band: solid
        Assert.Equal(0, ScatterFade.ForDistance(bounds, 80));
        Assert.Equal(128, ScatterFade.ForDistance(bounds, 90));  // halfway: half the pixels
        Assert.Equal(255, ScatterFade.ForDistance(bounds, 100)); // at the draw distance: gone
        // The fade folds into the LOD crossfade code like the occluder fade: half of a full level's pixels.
        Assert.InRange(LodMath.WithOccluderFade(127, ScatterFade.ForDistance(bounds, 90)), 62, 64);
        // Off by default, without a draw distance, and a band wider than the draw distance starts at the camera.
        Assert.Equal(float.PositiveInfinity, ScatterFade.Start(new ScatterPrototype().DrawDistance, new ScatterPrototype().FadeDistance));
        Assert.Equal(float.PositiveInfinity, ScatterFade.Start(0, 20));
        Assert.Equal(0f, ScatterFade.Start(10, 20));
        // Combined with an occluder fade, the kept fractions multiply.
        Assert.Equal(0, ScatterFade.Combine(0, 0));
        Assert.Equal(200, ScatterFade.Combine(200, 0));
        Assert.Equal(255 - 127 * 127 / 255, ScatterFade.Combine(128, 128));
        Assert.Equal(255, ScatterFade.Combine(255, 10));
    }

    [Fact]
    public void Scatter_culling_checks_frustum_draw_distance_and_shadows()
    {
        var view = CameraView.From3D(default, new Camera3D { Far = 500 }, new Transform3D(Vector3.Zero).ToMatrix(), 800, 600); // looks down -Z
        var frustum = Frustum.From(view.ViewProjection);
        ScatterInstance[] instances =
        [
            new(new Vector3(0, 0, -10), Quaternion.Identity, 1, 0),  // visible
            new(new Vector3(0, 0, 10), Quaternion.Identity, 1, 0),   // behind
            new(new Vector3(0, 0, -30), Quaternion.Identity, 1, 1),  // past its draw distance
            new(new Vector3(0, 0, -15), Quaternion.Identity, 1, 1),  // visible, no shadows
            new(new Vector3(0, 0, -5), Quaternion.Identity, 1, 2),   // invalid prototype
            new(new Vector3(0, 0, -5), Quaternion.Identity, 1, 9),   // no such prototype
            new(new Vector3(-30, 0, -10), Quaternion.Identity, 30, 0), // off to the side, but huge
        ];
        var matrices = instances.Select(i => i.ToMatrix()).ToArray();
        var visible = new int[8];
        var n = ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, Prototypes(), frustum, Vector3.Zero, false, visible);
        Assert.Equal([0, 3, 6], visible[..n]);
        n = ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, Prototypes(), frustum, Vector3.Zero, true, visible);
        Assert.Equal([0, 6], visible[..n]); // shadows: only casters
        // The field's transform moves everything: 100 m back, now nothing is in front.
        var field = Matrix4x4.CreateTranslation(0, 0, 200);
        Assert.Equal(0, ScatterCulling.Cull(instances, matrices, field, false, 1, Prototypes(), frustum, Vector3.Zero, false, visible));
        Assert.Equal(1, ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, Prototypes(), frustum, Vector3.Zero, false, visible.AsSpan(0, 1)));
    }

    [Fact]
    public void Scatter_shadows_stop_at_the_shadow_distance_and_the_instances_still_draw()
    {
        var view = CameraView.From3D(default, new Camera3D { Far = 500 }, new Transform3D(Vector3.Zero).ToMatrix(), 800, 600); // looks down -Z
        var frustum = Frustum.From(view.ViewProjection);
        ScatterInstance[] instances = [new(new Vector3(0, 0, -10), Quaternion.Identity, 1, 0), new(new Vector3(0, 0, -60), Quaternion.Identity, 1, 0)];
        var matrices = instances.Select(i => i.ToMatrix()).ToArray();
        var shadow = ScatterBounds.ShadowReach(40f, 100f);
        ScatterBounds[] prototypes =
        [
            new ScatterBounds { Valid = true, Radius = 1, DrawDistanceSquared = 100 * 100, CastShadows = true, ShadowDistance = shadow, ShadowDistanceSquared = shadow * shadow },
        ];
        var visible = new int[4];
        Assert.Equal(2, ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, prototypes, frustum, Vector3.Zero, false, visible));
        Assert.Equal(1, ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, prototypes, frustum, Vector3.Zero, true, visible));
        Assert.Equal(0, visible[0]);
        // The quality tier's distance scale stretches it like the draw distance.
        Assert.Equal(2, ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, prototypes, frustum, Vector3.Zero, true, visible, distanceScale: 1.6f));
        // 0, or one at or past the draw distance, casts as far as drawn.
        Assert.Equal(0f, ScatterBounds.ShadowReach(0f, 100f));
        Assert.Equal(0f, ScatterBounds.ShadowReach(150f, 100f));
        Assert.True(prototypes[0].CastsAt(40f));
        Assert.False(prototypes[0].CastsAt(41f));
        Assert.True(default(ScatterBounds).CastsAt(1e6f));
    }

    [Fact]
    public void A_model_prototype_can_take_the_lod_path_in_one_call()
    {
        var p = ScatterPrototype.ForModel(default, detailDistance: 30f, drawDistance: 150f, shadowDistance: 60f, name: "rock");
        Assert.Equal((LodMetric.Distance, 30f, true, 150f), (p.Lod.Metric, p.Lod.Level0.Threshold, p.Lod.Impostor, p.Lod.ImpostorThreshold));
        Assert.Equal((150f, 15f, 60f, 0.1f), (p.DrawDistance, p.FadeDistance, p.ShadowDistance, p.Lod.FadeBand));
        Assert.Equal(("rock", true, true), (p.Name, p.CastShadows, p.ReceiveShadows));
        Span<float> thresholds = stackalloc float[LodMath.MaxSlots];
        Assert.Equal(2, LodMath.Thresholds(p.Lod, p.Lod.LevelCount, impostors: true, thresholds)); // the model, then its impostor
        Assert.Equal(0f, new ScatterPrototype().ShadowDistance); // the default: as far as drawn
        Assert.Throws<ArgumentOutOfRangeException>(() => ScatterPrototype.ForModel(default, 0f, 10f));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScatterPrototype.ForModel(default, 20f, 10f));
    }

    [Fact]
    public void Lod_selection_and_scatter_culling_allocate_nothing()
    {
        var view = CameraView.From3D(default, new Camera3D(), new Transform3D(Vector3.Zero).ToMatrix(), 800, 600);
        var frustum = Frustum.From(view.ViewProjection);
        var instances = new ScatterInstance[500];
        for (var i = 0; i < instances.Length; i++)
            instances[i] = new ScatterInstance(new Vector3(i % 25 - 12, 0, -(i / 25) * 3 - 2), Quaternion.Identity, 1, i % 2);
        var matrices = instances.Select(i => i.ToMatrix()).ToArray();
        var prototypes = Prototypes();
        var visible = new int[instances.Length];
        var group = new LodGroup { Level0 = new LodLevel(Mesh.FromAssetId(1), 0.3f), Level1 = new LodLevel(Mesh.FromAssetId(2), 0.05f), Hysteresis = 0.1f };
        var faded = group with { FadeBand = 0.2f };
        var thresholds = new float[LodMath.MaxSlots];
        var lods = new Lods();
        var lodView = new LodView();
        lodView.Begin(view);
        var sum = 0;
        Action run = () =>
        {
            var n = ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, prototypes, frustum, view.Position, false, visible);
            var count = LodMath.Thresholds(group, 2, false, thresholds);
            for (var i = 0; i < n; i++)
            {
                var center = instances[visible[i]].Position;
                var a = lodView.Choose(group, lods, thresholds.AsSpan(0, count), center, 1f, visible[i], store: true);
                var b = lodView.Choose(faded, lods, thresholds.AsSpan(0, count), center, 1f, -1, store: false);
                sum += a.Slot + b.Next + a.PrimaryCode;
            }
        };
        run(); // warm up (grows the state table once)
        Allocations.AssertNone(run);
        Assert.True(sum > 0);
    }

    // ---------------------------------------------------------------- glTF extras

    [Fact]
    public void Gltf_lod_names_and_cutout_materials_are_read()
    {
        Assert.Equal(0, GltfExtras.LodSuffix("Tree_LOD0"));
        Assert.Equal(2, GltfExtras.LodSuffix("rock_lod2"));
        Assert.Equal(1, GltfExtras.LodSuffix("BushLOD1"));
        Assert.Equal(-1, GltfExtras.LodSuffix("Tree"));
        Assert.Equal(-1, GltfExtras.LodSuffix("Tree_LOD"));
        Assert.Equal(-1, GltfExtras.LodSuffix("Robot2"));
        Assert.Equal(-1, GltfExtras.LodSuffix(null));
        const string json = """
        {
          "materials": [ { "name": "bark" }, { "alphaMode": "MASK", "alphaCutoff": 0.3, "doubleSided": true }, { "alphaMode": "MASK" } ],
          "meshes": [
            { "name": "Fir_LOD0", "primitives": [ { "material": 0 }, { "material": 1 } ] },
            { "name": "Fir_LOD1", "primitives": [ { "material": 1, "mode": 4 }, { "mode": 1 } ] },
            { "name": "Base", "primitives": [ { } ] }
          ],
          "nodes": [ { "name": "Root" }, { "mesh": 0 }, { "mesh": 1, "name": "Tree_LOD1" }, { "mesh": 2 } ]
        }
        """;
        var extras = GltfExtras.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal([0f, 0.3f, 0.5f], extras.Cutoff);
        Assert.Equal([false, true, false], extras.DoubleSided);
        Assert.Equal([0, 0, 1, -1], extras.MeshLod); // the line primitive isn't a raylib mesh
        var asset = new ModelAsset { MeshLod = extras.MeshLod, MaxLod = 1 };
        Assert.True(asset.InLod(0, 0) && asset.InLod(3, 0) && asset.InLod(3, 1));
        Assert.False(asset.InLod(2, 0));
        Assert.True(asset.InLod(2, 3)); // past the file's levels: its coarsest
    }
}
