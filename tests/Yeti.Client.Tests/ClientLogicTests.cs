using System.Numerics;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// Window-free client logic from M9 and M11: animator timing, light limits, font keys, material uniforms, the shadow
/// fit and 2D culling.
/// </summary>
public class ClientLogicTests
{
    // ---------------------------------------------------------------- animator timing (D-031)

    private static Animator Playing(float speed = 1, bool loop = true) =>
        new() { Speed = speed, Loop = loop, Playing = true, CrossFade = 0.2f };

    [Fact]
    public void Animator_loops_forward_and_backward()
    {
        var a = Playing();
        Assert.Equal(0.5f, AnimatorTiming.Advance(ref a, 2f, 0.5f));
        Assert.Equal(0.25f, AnimatorTiming.Advance(ref a, 2f, 1.75f), 1e-5f); // 2.25 wraps to 0.25
        Assert.True(a.Playing);
        Assert.False(a.Finished);

        var back = Playing(speed: -1);
        Assert.Equal(1.5f, AnimatorTiming.Advance(ref back, 2f, 0.5f)); // -0.5 wraps to 1.5
        Assert.Equal(0.5f, AnimatorTiming.Advance(ref back, 2f, 1f));
    }

    [Fact]
    public void Animator_one_shot_clamps_stops_and_finishes()
    {
        var a = Playing(loop: false);
        AnimatorTiming.Advance(ref a, 1f, 0.6f);
        Assert.True(a.Playing);
        Assert.Equal(1f, AnimatorTiming.Advance(ref a, 1f, 0.6f));
        Assert.Equal(1f, a.Time);
        Assert.False(a.Playing);
        Assert.True(a.Finished);
        Assert.Equal(1f, AnimatorTiming.Advance(ref a, 1f, 0.6f)); // stays at the end

        var back = Playing(speed: -2, loop: false);
        back.Time = 1f;
        Assert.Equal(0f, AnimatorTiming.Advance(ref back, 1f, 0.75f));
        Assert.True(back.Finished);
    }

    [Fact]
    public void Animator_paused_or_zero_delta_does_not_advance()
    {
        var a = Playing();
        a.Time = 0.3f;
        a.Playing = false;
        Assert.Equal(0.3f, AnimatorTiming.Advance(ref a, 1f, 0.5f));
        a.Playing = true;
        Assert.Equal(0.3f, AnimatorTiming.Advance(ref a, 1f, 0f));
        a.Speed = 2;
        Assert.Equal(0.7f, AnimatorTiming.Advance(ref a, 1f, 0.2f), 1e-6f);
        // A zero-length clip: a looping one stays at 0, a one-shot finishes at once.
        var empty = Playing(loop: false);
        Assert.Equal(0f, AnimatorTiming.Advance(ref empty, 0f, 0.1f));
        Assert.True(empty.Finished);
    }

    [Fact]
    public void Crossfade_starts_only_between_two_different_valid_clips_of_the_same_set()
    {
        Assert.True(AnimatorTiming.StartsCrossFade(sameClipSet: true, currentIndex: 0, newIndex: 1, fade: 0.2f));
        Assert.False(AnimatorTiming.StartsCrossFade(true, 0, 0, 0.2f));  // same clip
        Assert.False(AnimatorTiming.StartsCrossFade(true, -1, 1, 0.2f)); // nothing playing yet
        Assert.False(AnimatorTiming.StartsCrossFade(true, 0, -1, 0.2f)); // unknown clip
        Assert.False(AnimatorTiming.StartsCrossFade(true, 0, 1, 0f));    // fade off
        Assert.False(AnimatorTiming.StartsCrossFade(false, 0, 1, 0.2f)); // a reloaded clip set
    }

    [Fact]
    public void Crossfade_blends_over_its_duration_while_the_old_clip_keeps_running()
    {
        float elapsed = 0, previousTime = 0.9f;
        var blends = new List<float>();
        for (var i = 0; i < 5; i++)
            blends.Add(AnimatorTiming.AdvanceCrossFade(ref elapsed, 0.2f, ref previousTime, previousDuration: 1f, dt: 0.05f, speed: 1f));
        Assert.Equal([0.25f, 0.5f, 0.75f, 1f, 1f], blends.Select(b => MathF.Round(b, 4)));
        Assert.Equal(0.15f, previousTime, 1e-5f); // 0.9 + 0.25 wraps in the 1 s clip

        // A negative speed runs the old clip backwards, but the fade clock still moves forward.
        elapsed = 0;
        previousTime = 0.1f;
        Assert.Equal(0.5f, AnimatorTiming.AdvanceCrossFade(ref elapsed, 0.2f, ref previousTime, 1f, 0.1f, -2f), 1e-6f);
        Assert.Equal(0.9f, previousTime, 1e-5f);
        // No duration: done at once.
        elapsed = 0;
        Assert.Equal(1f, AnimatorTiming.AdvanceCrossFade(ref elapsed, 0f, ref previousTime, 1f, 0.01f, 1f));
    }

    [Fact]
    public void Animators_Play_resets_the_component_without_a_window()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin());
        var animators = app.Resources.Get<Animators>();
        var e = app.World.CreateEntity(new Animator(default, "idle") { Time = 3, Playing = false, Finished = true });
        animators.Play(e, "run", crossFade: 0.4f);
        ref var a = ref e.Get<Animator>();
        Assert.Equal(("run", 0f, true, false), (a.Clip, a.Time, a.Playing, a.Finished));
        Assert.Equal(0, animators.BoneCount(e)); // no skinned instance without a loaded model
        Assert.Equal(-1, animators.FindBone(e, "hips"));
        Assert.False(animators.TryGetBoneMatrix(e, 0, out _));

        var plain = app.World.CreateEntity();
        animators.Play(plain, "run"); // no Animator: ignored
        Assert.False(plain.Has<Animator>());
    }

    // ---------------------------------------------------------------- light limits (D-041)

    [Theory]
    [InlineData(4, 8, 4, 52)] // the defaults
    [InlineData(1, 0, 0, 10)] // empty arrays still take one element
    [InlineData(16, 32, 4, 148)]
    [InlineData(2, 0, 30, 157)]
    public void Light_uniform_slots(int directional, int point, int spot, int slots) =>
        Assert.Equal(slots, Lighting.LightUniformSlots(directional, point, spot));

    [Fact]
    public void Light_limits_default_and_fit_the_budget()
    {
        var l = new Lighting();
        Assert.Equal((4, 8, 4), (l.MaxDirectionalLights, l.MaxPointLights, l.MaxSpotLights));
        Assert.Equal(160, Lighting.LightUniformBudget);
        Assert.True(Lighting.LightUniformSlots(l.MaxDirectionalLights, l.MaxPointLights, l.MaxSpotLights) <= Lighting.LightUniformBudget);

        l.MaxPointLights = 32;
        l.MaxSpotLights = 0;
        l.MaxDirectionalLights = 16; // 32 + 96 + 5 = 133
        Assert.Equal((16, 32, 0), (l.MaxDirectionalLights, l.MaxPointLights, l.MaxSpotLights));
    }

    [Fact]
    public void Light_limits_outside_their_range_or_the_budget_throw_and_change_nothing()
    {
        var l = new Lighting();
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxDirectionalLights = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxDirectionalLights = 17);
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxPointLights = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxPointLights = 65);
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxSpotLights = 65);
        // 64 point lights: 8 + 192 + 20 = 220 > 160.
        var e = Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxPointLights = 64);
        Assert.Contains("160", e.Message);
        Assert.Equal((4, 8, 4), (l.MaxDirectionalLights, l.MaxPointLights, l.MaxSpotLights));
        // Raising one past the budget needs the others lowered first (M16: shadowed spot and point lights count too).
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxSpotLights = 28); // 8 + 24 + 140 + 10 + 1 = 183
        l.MaxPointLights = 0;
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxSpotLights = 28); // 8 + 3 + 140 + 10 + 1 = 162
        l.MaxShadowedSpotLights = 0;
        l.MaxSpotLights = 28; // 8 + 3 + 140 + 0 + 1 = 152
        Assert.Equal(28, l.MaxSpotLights);
    }

    [Fact]
    public void Light_limits_freeze_once_compiled_into_shaders()
    {
        var l = new Lighting { MaxPointLights = 0, MaxSpotLights = 2 };
        var defines = l.FreezeDefines();
        Assert.Contains("#define MAX_DIRECTIONAL 4\n", defines);
        Assert.Contains("#define MAX_POINT 1\n", defines); // arrays keep one element
        Assert.Contains("#define MAX_SPOT 2\n", defines);
        Assert.Contains("#define YETI_SURFACE 1\n", defines);
        Assert.True(l.LimitsFrozen);
        Assert.Throws<InvalidOperationException>(() => l.MaxPointLights = 4);
        Assert.Throws<InvalidOperationException>(() => l.MaxDirectionalLights = 4); // even an unchanged value
        Assert.Equal(0, l.MaxPointLights);
    }

    // ---------------------------------------------------------------- fonts (D-041)

    [Fact]
    public void Font_keys_parse_every_option()
    {
        var k = FontKey.Parse("fonts/ui.ttf?size=24&glyphs=latin1,cyrillic,20AC,3040-309F&filter=point");
        Assert.Equal("fonts/ui.ttf", k.File);
        Assert.Equal(24, k.Size);
        Assert.Equal(TextureFilter.Point, k.Filter);
        Assert.Equal([UnicodeRanges.Latin1, UnicodeRanges.Cyrillic, CodepointRange.Single(0x20AC), UnicodeRanges.Hiragana], k.Glyphs);

        var plain = FontKey.Parse("a.ttf");
        Assert.Equal(("a.ttf", FontOptions.DefaultSize, TextureFilter.Bilinear), (plain.File, plain.Size, plain.Filter));
        Assert.Equal([UnicodeRanges.Ascii], plain.Glyphs);
    }

    [Theory]
    [InlineData("a.ttf?size=0")]
    [InlineData("a.ttf?size=-3")]
    [InlineData("a.ttf?size=big")]
    [InlineData("a.ttf?glyphs=")]
    [InlineData("a.ttf?glyphs=klingon")]
    [InlineData("a.ttf?glyphs=0042-0041")]  // reversed
    [InlineData("a.ttf?glyphs=110000")]     // past U+10FFFF
    [InlineData("a.ttf?filter=trilinear")]
    [InlineData("a.ttf?weight=bold")]
    public void Bad_font_keys_are_rejected(string key) =>
        Assert.Throws<ArgumentException>(() => FontKey.Parse(key));

    [Fact]
    public void Font_keys_round_trip_and_omit_defaults()
    {
        Assert.Equal("a.ttf", FontKey.Join("a.ttf", new FontOptions()));
        Assert.Equal("a.ttf", FontKey.Join("a.ttf", new FontOptions { Glyphs = [UnicodeRanges.Ascii] }));
        var options = new FontOptions
        {
            Size = 18,
            Glyphs = [UnicodeRanges.Ascii, UnicodeRanges.Greek, CodepointRange.Single(0x2603), new CodepointRange(0x1F600, 0x1F64F)],
            Filter = TextureFilter.Point,
        };
        var key = FontKey.Join("f.otf", options);
        Assert.Equal("f.otf?size=18&glyphs=ascii,greek,2603,1F600-1F64F&filter=point", key);
        var parsed = FontKey.Parse(key);
        Assert.Equal((18, TextureFilter.Point), (parsed.Size, parsed.Filter));
        Assert.Equal(options.Glyphs, parsed.Glyphs);
        Assert.Throws<ArgumentException>(() => FontKey.Join("f.otf", new FontOptions { Glyphs = [new CodepointRange(5, 1)] }));
    }

    [Fact]
    public void Unicode_ranges_and_codepoints()
    {
        Assert.Equal(95, UnicodeRanges.Ascii.Count);
        Assert.True(UnicodeRanges.Ascii.Contains('A'));
        Assert.False(UnicodeRanges.Ascii.Contains('\n'));
        Assert.All(UnicodeRanges.Named, n => Assert.True(n.Range.IsValid, n.Name));
        Assert.Equal(UnicodeRanges.Named.Length, UnicodeRanges.Named.Select(n => n.Name).Distinct().Count());

        // FromText: sorted, merged, control characters dropped, astral characters kept whole.
        var ranges = UnicodeRanges.FromText("cab\nzé😀a");
        Assert.Equal([new CodepointRange('a', 'c'), CodepointRange.Single('z'), CodepointRange.Single('é'), CodepointRange.Single(0x1F600)], ranges);
        Assert.Empty(UnicodeRanges.FromText(""));

        // Codepoints: union of overlapping ranges, without surrogates.
        var cps = FontKey.Codepoints([new CodepointRange(0x41, 0x43), new CodepointRange(0x42, 0x44), new CodepointRange(0xD7FF, 0xE000)]);
        Assert.Equal([0x41, 0x42, 0x43, 0x44, 0xD7FF, 0xE000], cps);
    }

    // ---------------------------------------------------------------- material uniforms (D-041)

    [Fact]
    public void Material_uniforms_fill_four_slots_and_overwrite_by_name()
    {
        var u = new MaterialUniforms();
        Assert.True(u.IsEmpty);
        u.Set("tint", Color.Red);
        u.Set("speed", 2.5f);
        u.Set("offset", new Vector2(1, 2));
        u.Set("mode", 3);
        Assert.False(u.IsEmpty);
        Assert.Equal(("tint", MaterialUniformKind.Vec4), (u[0].Name, u[0].Kind));
        Assert.Equal(new Vector4(230, 41, 55, 255) / 255f, u[0].Value);
        Assert.Equal((MaterialUniformKind.Float, 2.5f), (u[1].Kind, u[1].Value.X));
        Assert.Equal((MaterialUniformKind.Vec2, new Vector4(1, 2, 0, 0)), (u[2].Kind, u[2].Value));
        Assert.Equal((MaterialUniformKind.Int, 3f), (u[3].Kind, u[3].Value.X));

        u.Set("speed", new Vector3(1, 2, 3)); // same name: same slot, new kind
        Assert.Equal(("speed", MaterialUniformKind.Vec3, new Vector4(1, 2, 3, 0)), (u[1].Name, u[1].Kind, u[1].Value));
        var e = Assert.Throws<InvalidOperationException>(() => u.Set("fifth", 1f));
        Assert.Contains("4", e.Message);

        u.Remove("offset");
        Assert.Null(u[2].Name);
        u.Set("fifth", new Vector4(9)); // takes the freed slot
        Assert.Equal("fifth", u[2].Name);
        u.Remove("mode");
        u.Set("tex", default(Texture));
        Assert.Equal(("tex", MaterialUniformKind.Texture), (u[3].Name, u[3].Kind));
        Assert.Throws<InvalidOperationException>(() => u.Set("tex2", default(Texture)));
        u.Remove("missing"); // no-op
        Assert.Throws<ArgumentOutOfRangeException>(() => u[4]);
        Assert.Throws<ArgumentException>(() => u.Set("", 1f));
        Assert.ThrowsAny<ArgumentException>(() => u.Set(null!, 1f));
    }

    [Fact]
    public void Material_uniforms_are_plain_data_copied_by_value()
    {
        var a = new MaterialUniforms();
        a.Set("x", 1f);
        var b = a;
        b.Set("x", 2f);
        Assert.Equal(1f, a[0].Value.X);
        Assert.Equal(2f, b[0].Value.X);
    }

    // ---------------------------------------------------------------- shadow fit (D-030)

    private static CameraView View3D(Vector3 position, Quaternion rotation, Camera3D? camera = null) =>
        CameraView.From3D(default, camera ?? new Camera3D(), new Transform3D(position, rotation).ToMatrix(), 800, 600);

    private static readonly Vector3 Sun = Vector3.Normalize(new Vector3(-0.4f, -1f, -0.6f));

    [Fact]
    public void Shadow_fit_covers_the_view_slice_up_to_the_shadow_distance()
    {
        var view = View3D(new Vector3(3, 2, 5), Quaternion.CreateFromYawPitchRoll(0.6f, -0.2f, 0));
        var settings = new ShadowSettings { Distance = 25 };
        Assert.True(ShadowFits.TryFit(view, Sun, settings, 2048, [], out var fit));
        Assert.Equal(25f, fit.Distance);
        Assert.Equal(2f * fit.Radius / 2048, fit.Texel, 1e-6f);

        // Every point of the frustum within the shadow distance lands inside the map.
        if (!Matrix4x4.Invert(view.ViewProjection, out var inverse)) Assert.Fail("view not invertible");
        for (var x = -1f; x <= 1f; x += 0.5f)
            for (var y = -1f; y <= 1f; y += 0.5f)
                for (var z = -1f; z <= 1f; z += 0.25f)
                {
                    var v = Vector4.Transform(new Vector4(x, y, z, 1), inverse);
                    var p = new Vector3(v.X, v.Y, v.Z) / v.W;
                    if (Vector3.Dot(p - view.Position, view.Forward) > settings.Distance) continue;
                    var clip = Vector4.Transform(new Vector4(p, 1), fit.LightViewProjection);
                    Assert.InRange(clip.X / clip.W, -1.001f, 1.001f);
                    Assert.InRange(clip.Y / clip.W, -1.001f, 1.001f);
                    Assert.InRange(clip.Z / clip.W, -1.001f, 1.001f);
                }
    }

    [Fact]
    public void Shadow_fit_radius_does_not_change_as_the_camera_turns_and_the_center_snaps_to_texels()
    {
        var settings = new ShadowSettings { Distance = 30 };
        var radii = new List<float>();
        foreach (var yaw in new[] { 0f, 0.7f, 2f, -2.5f })
        {
            Assert.True(ShadowFits.TryFit(View3D(Vector3.Zero, Quaternion.CreateFromYawPitchRoll(yaw, -0.1f, 0)), Sun, settings, 1024, [], out var fit));
            radii.Add(fit.Radius);
            // The center sits on whole texels in light space (up to float rounding of the rotation).
            var local = Vector3.Transform(fit.Center, Matrix4x4.CreateLookAt(Vector3.Zero, Sun, Vector3.UnitY));
            var tx = local.X / fit.Texel;
            var ty = local.Y / fit.Texel;
            Assert.True(MathF.Abs(tx - MathF.Round(tx)) < 1e-2f && MathF.Abs(ty - MathF.Round(ty)) < 1e-2f, $"{tx}, {ty}");
        }
        Assert.All(radii, r => Assert.Equal(radii[0], r, 1e-3f));

        // Moving the camera less than a texel keeps the map's footprint where it was (no shimmering); only the depth
        // along the light may shift, which doesn't move shadow edges.
        ShadowFits.TryFit(View3D(new Vector3(0.001f, 0, 0), Quaternion.Identity), Sun, settings, 1024, [], out var a);
        ShadowFits.TryFit(View3D(new Vector3(0.002f, 0, 0), Quaternion.Identity), Sun, settings, 1024, [], out var b);
        Assert.Equal(a.View.M41, b.View.M41, 1e-4f);
        Assert.Equal(a.View.M42, b.View.M42, 1e-4f);
    }

    [Fact]
    public void Shadow_fit_extends_toward_the_light_only_for_casters_over_the_map()
    {
        var view = View3D(Vector3.Zero, Quaternion.Identity);
        var settings = new ShadowSettings { Distance = 20 };
        ShadowFits.TryFit(view, Sun, settings, 2048, [], out var bare);
        var depth = DepthRange(bare);

        // A caster high up toward the light, above the shadowed area: the depth range grows to include it.
        ShadowFits.TryFit(view, Sun, settings, 2048, [new RenderItem3D { CastShadows = true, Center = bare.Center - Sun * 200, Radius = 1 }], out var above);
        Assert.True(DepthRange(above) > depth + 150, $"{DepthRange(above)} vs {depth}");
        // The same caster far off to the side can't shadow the map: ignored. So is a non-caster.
        var side = Vector3.Normalize(Vector3.Cross(Sun, Vector3.UnitY)) * 500;
        ShadowFits.TryFit(view, Sun, settings, 2048, [new RenderItem3D { CastShadows = true, Center = bare.Center - Sun * 200 + side, Radius = 1 }], out var off);
        Assert.Equal(depth, DepthRange(off), 1e-3f);
        ShadowFits.TryFit(view, Sun, settings, 2048, [new RenderItem3D { CastShadows = false, Center = bare.Center - Sun * 200, Radius = 1 }], out var noCast);
        Assert.Equal(depth, DepthRange(noCast), 1e-3f);
        // The pull-back is capped.
        ShadowFits.TryFit(view, Sun, settings, 2048, [new RenderItem3D { CastShadows = true, Center = bare.Center - Sun * 1e6f, Radius = 1 }], out var far);
        Assert.Equal(2 * far.Radius + 1000, DepthRange(far), 1f);
    }

    [Fact]
    public void Shadow_fit_clamps_settings_and_converts_biases_to_texels()
    {
        var view = View3D(Vector3.Zero, Quaternion.Identity, new Camera3D { Far = 15 });
        var settings = new ShadowSettings { Distance = 100, DepthBias = 2, NormalBias = -1, Strength = 3, Softness = 9 };
        Assert.True(ShadowFits.TryFit(view, -Vector3.UnitY, settings, 512, [], out var fit)); // straight down: another up vector
        Assert.Equal(15f, fit.Distance); // clamped to the far plane
        Assert.Equal(0f, fit.NormalBias);
        Assert.Equal(1f, fit.Strength);
        Assert.Equal(2, fit.Kernel);
        Assert.Equal(2 * fit.Texel / DepthRange(fit), fit.DepthBias, 1e-6f);
        Assert.True(float.IsFinite(fit.View.M11));
    }

    /// <summary>The depth span of the fitted orthographic projection (GL clip z from -1 to 1).</summary>
    private static float DepthRange(in ShadowFit fit) => 2f / -fit.Projection.M33;

    // ---------------------------------------------------------------- 2D culling

    [Fact]
    public void Cull_keeps_items_on_a_visible_layer_whose_bounds_touch_the_view()
    {
        var queue = new RenderQueue();
        queue.Add(0, 0, new DrawOrder(0, 0), 0, new Vector2(10, 10), new Vector2(20, 20));    // inside
        queue.Add(0, 1, new DrawOrder(0, 0), 0, new Vector2(-50, -50), new Vector2(0, 0));    // touches the corner
        queue.Add(0, 2, new DrawOrder(0, 0), 0, new Vector2(101, 0), new Vector2(150, 10));   // right of it
        queue.Add(0, 3, new DrawOrder(0, 0), 0, new Vector2(0, -20), new Vector2(10, -0.01f)); // above it
        queue.Add(0, 4, new DrawOrder(3, 0), 0, new Vector2(10, 10), new Vector2(20, 20));    // layer 3
        queue.Add(0, 5, new DrawOrder(0, 0), 0, new Vector2(-1000, -1000), new Vector2(1000, 1000)); // covers it
        var min = Vector2.Zero;
        var max = new Vector2(100, 100);

        int[] Visible(uint mask) =>
            queue.Items.ToArray().Where(i => RenderSystem.IsVisible(i, mask, min, max)).Select(i => i.Payload).ToArray();

        Assert.Equal([0, 1, 5], Visible(1u << 0));
        Assert.Equal([0, 1, 4, 5], Visible(uint.MaxValue));
        Assert.Equal([4], Visible(1u << 3));
        Assert.Empty(Visible(0));
    }

    [Fact]
    public void Render_queue_grows_and_clears_keeping_insertion_sequence()
    {
        var queue = new RenderQueue();
        for (var i = 0; i < 600; i++) queue.Add(i % 3, i, new DrawOrder(i % 2, 0), 0, default, default);
        Assert.Equal(600, queue.Count);
        Assert.Equal(Enumerable.Range(0, 600), queue.Items.ToArray().Select(i => i.Sequence));
        Assert.Equal(1u << 1, queue.Items[1].LayerBit);
        queue.Clear();
        Assert.Equal(0, queue.Count);
        queue.Add(7, 9, new DrawOrder(40, 0), 0, default, default); // layer clamps to 31
        Assert.Equal((0, 7, 9, 1u << 31), (queue.Items[0].Sequence, queue.Items[0].Kind, queue.Items[0].Payload, queue.Items[0].LayerBit));
    }
}
