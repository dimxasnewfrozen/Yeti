using System.Numerics;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// Window-free M16 logic: cascade splits and fits, atlas layout, spot and point shadow cameras, shadowed-light
/// selection, the light budget with shadow slots, instancing batch grouping and per-instance culling, and the shader
/// include expansion.
/// </summary>
public class ShadowsInstancingTests
{
    private static CameraView View3D(Vector3 position, Quaternion rotation, Camera3D? camera = null) =>
        CameraView.From3D(default, camera ?? new Camera3D(), new Transform3D(position, rotation).ToMatrix(), 800, 600);

    private static readonly Vector3 Sun = Vector3.Normalize(new Vector3(-0.4f, -1f, -0.6f));

    // ---------------------------------------------------------------- cascade splits

    [Fact]
    public void Practical_splits_increase_and_end_at_the_distance()
    {
        Span<float> far = stackalloc float[4];
        ShadowMath.Splits(0.1f, 60f, 4, 0.75f, far);
        for (var i = 1; i < 4; i++) Assert.True(far[i] > far[i - 1]);
        Assert.Equal(60f, far[3]);
        // λ = 0.75 of the logarithmic split plus 0.25 of the uniform one.
        var log = 0.1f * MathF.Pow(600f, 0.25f);
        Assert.Equal(0.75f * log + 0.25f * (0.1f + 59.9f * 0.25f), far[0], 1e-4f);

        ShadowMath.Splits(1f, 41f, 4, 0f, far); // uniform
        Assert.Equal([11f, 21f, 31f, 41f], far.ToArray());
        ShadowMath.Splits(1f, 81f, 2, 1f, far[..2]); // logarithmic: the geometric mean
        Assert.Equal(9f, far[0], 1e-4f);
        Assert.Equal(81f, far[1]);
    }

    [Fact]
    public void Splits_survive_bad_input()
    {
        Span<float> far = stackalloc float[3];
        ShadowMath.Splits(float.NaN, float.PositiveInfinity, 3, float.NaN, far); // non-finite lambda means 0.75
        for (var i = 0; i < 3; i++) Assert.True(float.IsFinite(far[i]) && far[i] > 0);
        for (var i = 1; i < 3; i++) Assert.True(far[i] > far[i - 1]);
        ShadowMath.Splits(5f, 1f, 3, 2f, far); // distance below near: still strictly increasing
        for (var i = 1; i < 3; i++) Assert.True(far[i] > far[i - 1]);
        ShadowMath.Splits(0.1f, 10f, 0, 0.5f, far); // no cascades: nothing written, no throw
    }

    // ---------------------------------------------------------------- cascade fits

    [Fact]
    public void Each_cascade_covers_its_slice_and_snaps_to_its_own_texels()
    {
        var view = View3D(new Vector3(3, 2, 5), Quaternion.CreateFromYawPitchRoll(0.6f, -0.2f, 0));
        var settings = new ShadowSettings { Distance = 50, Cascades = 4 };
        var fits = new ShadowFit[4];
        var splits = new float[4];
        Assert.True(ShadowMap.TryFitCascades(view, Sun, settings, 1024, [], fits, splits, out var count));
        Assert.Equal(4, count);
        Assert.Equal(50f, splits[3]);
        Assert.All(fits, f => Assert.Equal(50f, f.Distance)); // the fade distance is the whole shadow distance

        if (!Matrix4x4.Invert(view.ViewProjection, out var inverse)) Assert.Fail("view not invertible");
        var rotation = Matrix4x4.CreateLookAt(Vector3.Zero, Sun, Vector3.UnitY);
        for (var k = 0; k < count; k++)
        {
            var from = k == 0 ? 0f : splits[k - 1];
            // Every frustum point of the slice lands inside the cascade's map.
            for (var x = -1f; x <= 1f; x += 0.5f)
                for (var y = -1f; y <= 1f; y += 0.5f)
                    for (var z = -1f; z <= 1f; z += 0.05f)
                    {
                        var v = Vector4.Transform(new Vector4(x, y, z, 1), inverse);
                        var p = new Vector3(v.X, v.Y, v.Z) / v.W;
                        var depth = Vector3.Dot(p - view.Position, view.Forward);
                        if (depth < from || depth > splits[k]) continue;
                        var clip = Vector4.Transform(new Vector4(p, 1), fits[k].LightViewProjection);
                        Assert.InRange(clip.X / clip.W, -1.001f, 1.001f);
                        Assert.InRange(clip.Y / clip.W, -1.001f, 1.001f);
                    }
            // Its center sits on its own texel grid, and nearer cascades have smaller texels.
            var local = Vector3.Transform(fits[k].Center, rotation);
            var tx = local.X / fits[k].Texel;
            var ty = local.Y / fits[k].Texel;
            Assert.True(MathF.Abs(tx - MathF.Round(tx)) < 2e-2f && MathF.Abs(ty - MathF.Round(ty)) < 2e-2f, $"cascade {k}: {tx}, {ty}");
            Assert.Equal(2f * fits[k].Radius / 1024, fits[k].Texel, 1e-6f);
            if (k > 0) Assert.True(fits[k].Texel > fits[k - 1].Texel);
        }
    }

    [Fact]
    public void Cascade_radii_do_not_change_as_the_camera_turns()
    {
        var settings = new ShadowSettings { Distance = 40, Cascades = 3 };
        var fits = new ShadowFit[4];
        var splits = new float[4];
        float[]? first = null;
        foreach (var yaw in new[] { 0f, 0.9f, 2.2f, -2.7f })
        {
            Assert.True(ShadowMap.TryFitCascades(View3D(Vector3.Zero, Quaternion.CreateFromYawPitchRoll(yaw, -0.15f, 0)), Sun, settings, 1024, [], fits, splits, out var count));
            Assert.Equal(3, count);
            var radii = fits.Take(count).Select(f => f.Radius).ToArray();
            first ??= radii;
            for (var k = 0; k < count; k++) Assert.Equal(first[k], radii[k], 1e-3f);
        }
    }

    [Fact]
    public void One_cascade_is_the_single_map_fit_and_counts_are_clamped()
    {
        var view = View3D(new Vector3(1, 2, 3), Quaternion.CreateFromYawPitchRoll(0.3f, -0.2f, 0));
        var fits = new ShadowFit[4];
        var splits = new float[4];
        var settings = new ShadowSettings { Distance = 30 };
        Assert.True(ShadowMap.TryFitCascades(view, Sun, settings, 2048, [], fits, splits, out var count));
        Assert.Equal(1, count);
        Assert.True(ShadowMap.TryFit(view, Sun, settings, 2048, [], out var single));
        Assert.Equal(single.LightViewProjection, fits[0].LightViewProjection);
        Assert.Equal([30f, 30f, 30f, 30f], splits);

        Assert.True(ShadowMap.TryFitCascades(view, Sun, settings with { Cascades = 9 }, 1024, [], fits, splits, out count));
        Assert.Equal(ShadowSettings.MaxCascades, count);
        Assert.True(ShadowMap.TryFitCascades(view, Sun, settings with { Cascades = -3 }, 1024, [], fits, splits, out count));
        Assert.Equal(1, count);
    }

    [Fact]
    public void Shadow_settings_defaults_keep_one_cascade()
    {
        var s = new ShadowSettings();
        Assert.Equal((1, 0.75f, 0.1f, false, 512, 0.1f), (s.Cascades, s.CascadeSplitLambda, s.CascadeBlend, s.DebugCascades, s.LocalResolution, s.LocalNear));
        Assert.Equal((true, 40f, 2048), (s.Enabled, s.Distance, s.Resolution));
    }

    // ---------------------------------------------------------------- atlas layout

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(2, 2, 1)]
    [InlineData(3, 2, 2)]
    [InlineData(4, 2, 2)]
    [InlineData(6, 3, 2)]
    [InlineData(8, 3, 3)] // the default local atlas: 2 spot tiles + 6 point faces
    [InlineData(64, 8, 8)]
    public void Atlas_grids_are_as_square_as_possible(int tiles, int columns, int rows) =>
        Assert.Equal((columns, rows), ShadowMath.Grid(tiles));

    [Fact]
    public void Tile_rects_cover_the_grid()
    {
        Assert.Equal(new Vector4(0, 0, 0.5f, 0.5f), ShadowMath.TileRect(0, 2, 2));
        Assert.Equal(new Vector4(0.5f, 0.5f, 0.5f, 0.5f), ShadowMath.TileRect(3, 2, 2));
        var r = ShadowMath.TileRect(5, 3, 3);
        Assert.Equal(2f / 3, r.X, 1e-6f);
        Assert.Equal(1f / 3, r.Y, 1e-6f);
    }

    // ---------------------------------------------------------------- spot and point shadow cameras

    [Fact]
    public void Spot_camera_sees_its_whole_cone()
    {
        var position = new Vector3(1, 5, 2);
        var direction = Vector3.Normalize(new Vector3(0.3f, -1, 0.2f));
        var cone = LightSelection.SpotCone(15f, 30f);
        var fit = ShadowMath.Spot(position, direction, cone.Y, 10f, 0.1f, 512);
        Assert.Equal((0.1f, 10f), (fit.Near, fit.Far));

        // A point on the cone's edge, 6 m out, is inside the map with the border to spare.
        var side = Vector3.Normalize(Vector3.Cross(direction, Vector3.UnitX));
        var edge = position + 6f * Vector3.Normalize(direction * MathF.Cos(30f * MathF.PI / 180) + side * MathF.Sin(30f * MathF.PI / 180));
        var clip = Vector4.Transform(new Vector4(edge, 1), fit.ViewProjection);
        var ndc = MathF.Max(MathF.Abs(clip.X / clip.W), MathF.Abs(clip.Y / clip.W));
        Assert.InRange(ndc, 0.6f, 1f - 2f * ShadowMath.TileBorder / 512 + 1e-3f); // split between x and y by the view's roll
        Assert.Equal(Vector3.Dot(edge - position, direction), clip.W, 1e-3f); // w is the distance along the axis, which the shader compares

        // One texel at 1 m along the axis, by the projection.
        var a = Vector4.Transform(new Vector4(position + direction, 1), fit.ViewProjection);
        Assert.Equal(2f / (fit.Projection.M11 * 512), fit.TexelPerMeter, 1e-5f);
        Assert.Equal(0f, a.X / a.W, 1e-5f);

        var wide = ShadowMath.Spot(position, -Vector3.UnitY, LightSelection.SpotCone(0, 89).Y, 10f, 0f, 512); // straight down, 178° cone
        Assert.True(float.IsFinite(wide.ViewProjection.M11) && wide.Projection.M11 > 0); // capped below 180°
        Assert.Equal(0.1f, wide.Near); // a non-positive near falls back to 0.1
    }

    [Fact]
    public void Point_faces_cover_every_direction_like_the_shader_projects_them()
    {
        var position = new Vector3(-5, 3, 5);
        const int resolution = 512;
        var scale = ShadowMath.PointScale(resolution);
        Assert.Equal((resolution - 2f * ShadowMath.TileBorder) / resolution, scale, 1e-6f);
        var rng = new Random(3);
        for (var n = 0; n < 200; n++)
        {
            var d = Vector3.Normalize(new Vector3((float)rng.NextDouble() * 2 - 1, (float)rng.NextDouble() * 2 - 1, (float)rng.NextDouble() * 2 - 1)) * (0.5f + 8f * (float)rng.NextDouble());
            var face = ShadowMath.Face(d);
            var fit = ShadowMath.PointFace(position, face, 10f, 0.1f, resolution);
            var clip = Vector4.Transform(new Vector4(position + d, 1), fit.ViewProjection);
            var ndc = new Vector2(clip.X, clip.Y) / clip.W;
            Assert.InRange(MathF.Max(MathF.Abs(ndc.X), MathF.Abs(ndc.Y)), 0f, scale + 1e-4f); // inside the face, within the border

            // yeti_lighting.glsl's yetiPointShadow: the same face axes and scale give the same ndc.
            var dir = ShadowMath.FaceDirection(face);
            var zAxis = -dir;
            var xAxis = Vector3.Normalize(Vector3.Cross(ShadowMath.FaceUp(face), zAxis));
            var yAxis = Vector3.Cross(zAxis, xAxis);
            var along = Vector3.Dot(d, dir);
            var shader = new Vector2(Vector3.Dot(d, xAxis), Vector3.Dot(d, yAxis)) * scale / along;
            Assert.Equal(ndc.X, shader.X, 1e-4f);
            Assert.Equal(ndc.Y, shader.Y, 1e-4f);
            Assert.Equal(along, clip.W, 1e-4f);
        }
        Assert.Equal(2f / (scale * resolution), ShadowMath.PointFace(position, 0, 10f, 0.1f, resolution).TexelPerMeter, 1e-6f);
    }

    [Theory]
    [InlineData(1, 0.2f, 0.1f, 0)]
    [InlineData(-1, 0.2f, 0.1f, 1)]
    [InlineData(0.1f, 2, -1, 2)]
    [InlineData(0.1f, -2, 1, 3)]
    [InlineData(0.1f, 0.2f, 3, 4)]
    [InlineData(0.1f, 0.2f, -3, 5)]
    public void Point_face_is_the_major_axis(float x, float y, float z, int face) =>
        Assert.Equal(face, ShadowMath.Face(new Vector3(x, y, z)));

    // ---------------------------------------------------------------- shadowed-light selection

    private static LightData Light(bool casts) => new() { CastShadows = casts, Intensity = 1, Range = 5 };

    [Fact]
    public void Shadow_casters_move_to_the_front_up_to_the_limit()
    {
        LightData[] all = [Light(false), Light(true), Light(false), Light(true), Light(true)];
        int[] picked = [0, 1, 2, 3, 4]; // best first
        Assert.Equal(2, LightSelection.ShadowedFirst(all, picked, 2));
        Assert.Equal([1, 3, 0, 2, 4], picked); // the third caster is past the limit: it stays among the rest, in order

        picked = [4, 2, 0];
        Assert.Equal(1, LightSelection.ShadowedFirst(all, picked, 3));
        Assert.Equal([4, 2, 0], picked);

        picked = [3, 1, 0];
        Assert.Equal(0, LightSelection.ShadowedFirst(all, picked, 0)); // a limit of 0 changes nothing
        Assert.Equal([3, 1, 0], picked);
        Assert.Equal(0, LightSelection.ShadowedFirst(all, [], 2));

        picked = [0, 2];
        Assert.Equal(0, LightSelection.ShadowedFirst(all, picked, 2)); // no casters
        Assert.Equal([0, 2], picked);
    }

    [Fact]
    public void Shadow_selection_allocates_nothing()
    {
        LightData[] all = [Light(false), Light(true), Light(true)];
        var picked = new int[3];
        Span<float> far = stackalloc float[4];
        for (var i = 0; i < 100; i++)
        {
            picked[0] = 0; picked[1] = 1; picked[2] = 2;
            LightSelection.ShadowedFirst(all, picked, 1);
            ShadowMath.Splits(0.1f, 50, 4, 0.7f, far);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            picked[0] = 0; picked[1] = 1; picked[2] = 2;
            LightSelection.ShadowedFirst(all, picked, 1);
            ShadowMath.Splits(0.1f, 50, 4, 0.7f, far);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // ---------------------------------------------------------------- light budget

    [Theory]
    [InlineData(4, 8, 4, 2, 1, 63)] // the defaults
    [InlineData(4, 8, 4, 0, 0, 52)] // the pre-M16 cost
    [InlineData(1, 0, 0, 0, 0, 10)]
    [InlineData(1, 1, 1, 16, 8, 98)]
    public void Light_uniform_slots_count_the_shadowed_lights(int d, int p, int s, int ss, int sp, int slots) =>
        Assert.Equal(slots, Lighting.LightUniformSlots(d, p, s, ss, sp));

    [Fact]
    public void Shadowed_limits_default_check_their_range_and_the_budget()
    {
        var l = new Lighting();
        Assert.Equal((2, 1), (l.MaxShadowedSpotLights, l.MaxShadowedPointLights));
        Assert.Equal(63, Lighting.LightUniformSlots(l.MaxDirectionalLights, l.MaxPointLights, l.MaxSpotLights, l.MaxShadowedSpotLights, l.MaxShadowedPointLights));
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxShadowedSpotLights = 17);
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxShadowedPointLights = 9);
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxShadowedSpotLights = -1);
        l.MaxShadowedSpotLights = 16; // 52 + 80 + 1 = 133
        l.MaxShadowedPointLights = 8; // 140
        l.MaxPointLights = 14; // 158
        Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxPointLights = 15); // 161: over
        var e = Assert.Throws<ArgumentOutOfRangeException>(() => l.MaxSpotLights = 5);
        Assert.Contains("shadowed spot", e.Message);

        var defines = new Lighting { MaxShadowedSpotLights = 3, MaxShadowedPointLights = 0 }.FreezeDefines();
        Assert.Contains("#define MAX_SHADOW_SPOT 3\n", defines);
        Assert.Contains("#define MAX_SHADOW_POINT 1\n", defines); // arrays keep one element
        Assert.Contains("#define MAX_CASCADES 4\n", defines);
    }

    [Fact]
    public void Shadow_texture_units_stay_clear_of_material_units()
    {
        Assert.Equal(14, LitShader.ShadowSlot);
        Assert.Equal(15, LitShader.LocalShadowSlot); // GL 3.3 guarantees 16 fragment units: 0..15
        Assert.True(1 + MaterialUniforms.Capacity < LitShader.ShadowSlot); // albedo 0, material uniform textures 1..4
    }

    // ---------------------------------------------------------------- instancing batches

    private static MeshRendererKind.Item Renderer(int mesh, Color albedo, float emissive = 0, int texture = 0, bool receive = true) => new()
    {
        Mesh = mesh,
        Material = new Material(albedo) { Emissive = emissive, Texture = Texture.FromAssetId(texture) },
        ReceiveShadows = receive,
    };

    private static RenderItem3D[] Run(int count, params int[] transparent)
    {
        var run = new RenderItem3D[count];
        for (var i = 0; i < count; i++) run[i] = new RenderItem3D { Payload = i, Transparent = transparent.Contains(i) };
        return run;
    }

    [Fact]
    public void Batches_group_neighbours_with_the_same_mesh_and_material_whatever_their_albedo()
    {
        MeshRendererKind.Item[] payloads =
        [
            Renderer(1, Color.Red), Renderer(1, Color.Blue), Renderer(1, Color.White), // one batch: tints differ
            Renderer(2, Color.Red), // another mesh
            Renderer(2, Color.Red, emissive: 0.5f), // another emissive
            Renderer(2, Color.Red, emissive: 0.5f, texture: 7), // another texture: separate in the lit pass...
            Renderer(2, Color.Red, emissive: 0.5f, receive: false),
        ];
        var run = Run(payloads.Length);
        Assert.Equal(3, MeshRendererKind.BatchEnd(run, payloads, 0, false));
        Assert.Equal(4, MeshRendererKind.BatchEnd(run, payloads, 3, false));
        Assert.Equal(5, MeshRendererKind.BatchEnd(run, payloads, 4, false));
        Assert.Equal(6, MeshRendererKind.BatchEnd(run, payloads, 5, false));
        // ...but the depth pass only cares about the mesh, the shader and its uniforms.
        Assert.Equal(7, MeshRendererKind.BatchEnd(run, payloads, 3, true));
    }

    [Fact]
    public void Transparent_items_and_different_uniforms_never_batch()
    {
        MeshRendererKind.Item[] payloads = [Renderer(1, Color.Red), Renderer(1, Color.Red), Renderer(1, Color.Red), Renderer(1, Color.Red)];
        var run = Run(4, 1);
        Assert.Equal(1, MeshRendererKind.BatchEnd(run, payloads, 0, false)); // stops before the transparent one
        Assert.Equal(2, MeshRendererKind.BatchEnd(run, payloads, 1, false)); // a transparent item is a batch of one
        Assert.Equal(4, MeshRendererKind.BatchEnd(run, payloads, 2, false));

        payloads[3].Material.Uniforms.Set("wind", 2f);
        Assert.Equal(3, MeshRendererKind.BatchEnd(run, payloads, 2, true));
        var same = payloads[3];
        Assert.True(MeshRendererKind.SameBatch(payloads[3], same, false)); // equal uniforms (same name, kind, value)
        same.Material.Uniforms.Set("wind", 3f);
        Assert.False(MeshRendererKind.SameBatch(payloads[3], same, true));
    }

    // ---------------------------------------------------------------- per-instance culling

    private static Frustum LookDownMinusZ() =>
        Frustum.From(Matrix4x4.CreateLookAt(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY) * CameraView.GlPerspective(MathF.PI / 2, 1, 0.1f, 100));

    [Fact]
    public void Instances_outside_the_frustum_are_culled_and_tinted_by_albedo()
    {
        Matrix4x4[] worlds =
        [
            Matrix4x4.CreateTranslation(0, 0, -10), // in view
            Matrix4x4.CreateTranslation(0, 0, 10), // behind
            Matrix4x4.CreateScale(4) * Matrix4x4.CreateTranslation(13.5f, 0, -10), // off to the side, but its scaled sphere reaches in
            Matrix4x4.CreateTranslation(0, 0, -200), // past the far plane
        ];
        Color[] tints = [Color.White, new Color(255, 0, 0)];
        var output = new InstanceData[4];
        var n = InstanceMath.Cull(worlds, tints, new Color(128, 255, 255), Vector3.Zero, 1f, LookDownMinusZ(), true, output);
        Assert.Equal(2, n);
        Assert.Equal(worlds[0], output[0].World);
        Assert.Equal(worlds[2], output[1].World);
        Assert.Equal(InstanceData.Pack(new Color(128, 255, 255)), output[0].Color);
        Assert.Equal(InstanceData.Pack(new Color(128, 0, 0)), output[1].Color); // the last tint repeats, times the albedo

        Assert.Equal(4, InstanceMath.Cull(worlds, [], Color.White, Vector3.Zero, 1f, LookDownMinusZ(), false, output)); // no culling
        Assert.All(output, o => Assert.Equal(uint.MaxValue, o.Color)); // no tints: white
        Assert.Equal(1, InstanceMath.Cull(worlds, [], Color.White, Vector3.Zero, 1f, LookDownMinusZ(), false, output.AsSpan(0, 1))); // output-bound
    }

    [Fact]
    public void Instance_scale_bound_never_underestimates()
    {
        var rng = new Random(9);
        for (var i = 0; i < 100; i++)
        {
            var m = Matrix4x4.CreateFromYawPitchRoll((float)rng.NextDouble() * 6, (float)rng.NextDouble() * 6, 0)
                    * Matrix4x4.CreateScale(0.1f + 3 * (float)rng.NextDouble(), 0.1f + 3 * (float)rng.NextDouble(), 0.1f + 3 * (float)rng.NextDouble())
                    * Matrix4x4.CreateFromYawPitchRoll((float)rng.NextDouble() * 6, 0, (float)rng.NextDouble() * 6);
            var exact = RenderQueue3D.MaxScale(m);
            var bound = InstanceMath.ScaleBound(m);
            Assert.True(bound >= exact * 0.99999f && bound <= exact * 1.7321f, $"{bound} vs {exact}");
        }
    }

    [Fact]
    public void Instance_bounds_enclose_every_instance()
    {
        Matrix4x4[] worlds = [Matrix4x4.CreateTranslation(-5, 0, 0), Matrix4x4.CreateScale(2) * Matrix4x4.CreateTranslation(5, 1, 0)];
        var (center, radius) = InstanceMath.Bounds(worlds, new Vector3(0, 0.5f, 0), 1f);
        Assert.True(Vector3.Distance(center, new Vector3(-5, 0.5f, 0)) + 1f <= radius + 1e-4f);
        Assert.True(Vector3.Distance(center, new Vector3(5, 2f, 0)) + 2f * InstanceMath.ScaleBound(worlds[1]) / 2f <= radius + 1e-4f);
        Assert.Equal((Vector3.Zero, 0f), InstanceMath.Bounds([], Vector3.Zero, 1f));
    }

    [Fact]
    public void Culling_allocates_nothing()
    {
        var worlds = new Matrix4x4[64];
        for (var i = 0; i < worlds.Length; i++) worlds[i] = Matrix4x4.CreateTranslation(i - 32, 0, -10);
        var output = new InstanceData[64];
        var frustum = LookDownMinusZ();
        for (var i = 0; i < 50; i++) InstanceMath.Cull(worlds, [], Color.White, Vector3.Zero, 0.5f, frustum, true, output);
        // The runtime can do one-time work on this thread during a window (tiered/PGO recompilation, a few KB once,
        // late when the machine is loaded). A real allocation shows in every window, so the cleanest of a few must be 0.
        var fewest = long.MaxValue;
        for (var window = 0; window < 5 && fewest != 0; window++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 50; i++) InstanceMath.Cull(worlds, [], Color.White, Vector3.Zero, 0.5f, frustum, true, output);
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.Equal(0, fewest);
    }

    [Fact]
    public void Instance_data_is_72_bytes_with_the_tint_then_the_bone_offset()
    {
        Assert.Equal(72, System.Runtime.CompilerServices.Unsafe.SizeOf<InstanceData>());
        Assert.Equal(64, (int)System.Runtime.InteropServices.Marshal.OffsetOf<InstanceData>(nameof(InstanceData.Color)));
        Assert.Equal(68, (int)System.Runtime.InteropServices.Marshal.OffsetOf<InstanceData>(nameof(InstanceData.BoneOffset)));
        Assert.Equal(0x04030201u, InstanceData.Pack(new Color(1, 2, 3, 4))); // RGBA bytes in memory order
    }

    // ---------------------------------------------------------------- settings and the explicit API

    [Fact]
    public void Instancing_settings_check_their_ranges()
    {
        var s = new Instancing();
        Assert.Equal((true, 2, 16384), (s.Enabled, s.MinBatchSize, s.MaxInstancesPerDraw));
        Assert.Throws<ArgumentOutOfRangeException>(() => s.MinBatchSize = 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.MaxInstancesPerDraw = 63);
        s.MinBatchSize = 8;
        s.MaxInstancesPerDraw = 64;
        Assert.Equal((8, 64), (s.MinBatchSize, s.MaxInstancesPerDraw));
    }

    [Fact]
    public void Render_stats_add_up_and_reset()
    {
        var stats = new RenderStats { MeshDraws = 5, InstancedDraws = 2, Instances = 900, ShadowPasses = 4 };
        Assert.Equal(7, stats.DrawCalls);
        stats.Reset();
        Assert.Equal((0, 0, 0, 0), (stats.DrawCalls, stats.Instances, stats.ShadowPasses, stats.MeshDraws));
    }

    [Fact]
    public void Mesh_instances_add_set_and_remove()
    {
        var set = new MeshInstances(default, new Material(), capacity: 1);
        Assert.Equal(0, set.Add(Matrix4x4.CreateTranslation(1, 0, 0)));
        Assert.Equal(1, set.Add(Matrix4x4.CreateTranslation(2, 0, 0), Color.Red)); // grows
        set.Add(Matrix4x4.CreateTranslation(3, 0, 0), Color.Blue);
        set.RemoveAt(0); // the last moves into its place
        Assert.Equal(2, set.Count);
        Assert.Equal(3f, set.Worlds[0].M41);
        Assert.Equal(Color.Blue, set.Tints[0]);
        set.Set(1, Matrix4x4.CreateTranslation(9, 0, 0));
        Assert.Equal(9f, set.Worlds[1].M41);
        Assert.Throws<ArgumentOutOfRangeException>(() => set.Set(2, Matrix4x4.Identity));
        set.Clear();
        Assert.Equal(0, set.Count);
    }

    [Fact]
    public void Mesh_instances_recompute_their_bounds_when_the_mesh_is_reloaded()
    {
        var set = new MeshInstances(default, new Material());
        set.Add(Matrix4x4.CreateTranslation(-5, 0, 0));
        set.Add(Matrix4x4.CreateTranslation(5, 0, 0));
        var unit = new BoundingSphere(Vector3.Zero, 1f);
        var (center, radius) = set.Bounds(unit);
        Assert.Equal(Vector3.Zero, center);
        Assert.InRange(radius, 6f, 7f); // 5 + the mesh radius times a conservative scale bound
        var scale = radius - 5f;
        Assert.Equal((center, radius), set.Bounds(unit)); // cached

        // Hot reload: same handle, a bigger, offset mesh. The set's sphere follows without MarkChanged.
        (center, radius) = set.Bounds(new BoundingSphere(new Vector3(0, 2, 0), 3f));
        Assert.Equal(new Vector3(0, 2, 0), center);
        Assert.Equal(5f + 3f * scale, radius, 1e-4f);
    }

    [Fact]
    public void Only_shaders_that_position_instances_through_the_include_are_batched()
    {
        var t = (int)InstancedDrawer.TransformLocation;
        Assert.True(InstancedDrawer.SupportsLocations(t, 3, 4, 5)); // yetiClipPosition keeps matView and matProjection active
        Assert.False(InstancedDrawer.SupportsLocations(t, 3, -1, -1)); // gl_Position = mvp * ...: every instance in one place
        Assert.False(InstancedDrawer.SupportsLocations(t, 3, 4, -1));
        Assert.False(InstancedDrawer.SupportsLocations(-1, 3, 4, 5)); // no include
        Assert.False(InstancedDrawer.SupportsLocations(t, -1, 4, 5));
        Assert.False(InstancedDrawer.SupportsLocations(t + 1, 3, 4, 5)); // attribute somewhere else
    }

    // ---------------------------------------------------------------- shader includes

    [Fact]
    public void Engine_includes_expand_once_and_others_are_left_alone()
    {
        var source = "#version 330\n#include \"yeti_vertex.glsl\"\n#include \"yeti_vertex.glsl\"\n#include \"mine.glsl\"\nvoid main() {}\n";
        var expanded = LitShader.ExpandIncludes(source, name => $"// <{name}>");
        Assert.Equal("#version 330\n// <yeti_vertex.glsl>\n\n\n#include \"mine.glsl\"\nvoid main() {}\n", expanded);
        Assert.Equal("void main() {}", LitShader.ExpandIncludes("void main() {}", _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void Includes_inside_comments_are_left_alone_and_the_real_one_expands()
    {
        var source = string.Join("\n",
            "#version 330",
            "// #include \"yeti_vertex.glsl\"",
            "/* old:",
            "#include \"yeti_vertex.glsl\"",
            "   #include \"yeti_lighting.glsl\"",
            "*/",
            "/* one-liner */ #include \"yeti_lighting.glsl\"",
            "  #include \"yeti_vertex.glsl\"  // the real one",
            "x /* opens", "#include \"yeti_lighting.glsl\" */",
            "\t#include  \"yeti_lighting.glsl\"\r",
            "void main() {}");
        var expanded = LitShader.ExpandIncludes(source, name => $"<{name}>");
        Assert.Equal(string.Join("\n",
            "#version 330",
            "// #include \"yeti_vertex.glsl\"",
            "/* old:",
            "#include \"yeti_vertex.glsl\"",
            "   #include \"yeti_lighting.glsl\"",
            "*/",
            "/* one-liner */ #include \"yeti_lighting.glsl\"", // not a directive line: it does not start with #include
            "<yeti_vertex.glsl>\n",
            "x /* opens", "#include \"yeti_lighting.glsl\" */",
            "<yeti_lighting.glsl>\n", // CRLF and extra spaces still count
            "void main() {}"), expanded);
    }

    [Fact]
    public void Built_in_shaders_preprocess_into_glsl_330_with_the_hooks()
    {
        var defines = new Lighting().FreezeDefines();
        foreach (var (file, needs) in new[]
                 {
                     ("lit.vert", "void yetiDeform("), ("shadow.vert", "void yetiDeform("), ("lit.frag", "vec3 yetiLight("),
                 })
        {
            var glsl = LitShader.Preprocess(LitShader.ReadResource(file), defines);
            Assert.StartsWith("#version 330", glsl);
            Assert.True(glsl.IndexOf("#define YETI_SURFACE 1\n", StringComparison.Ordinal) < glsl.IndexOf("void main", StringComparison.Ordinal));
            Assert.DoesNotContain(glsl.Split('\n'), line => line.TrimStart().StartsWith("#include", StringComparison.Ordinal));
            Assert.Contains(needs, glsl);
        }
        // The skinning hook is called before the model transform in both vertex shaders.
        foreach (var file in new[] { "lit.vert", "shadow.vert" })
        {
            var main = LitShader.ReadResource(file);
            Assert.True(main.IndexOf("yetiDeform(position, normal)", StringComparison.Ordinal) < main.IndexOf("yetiModelMatrix()", StringComparison.Ordinal), file);
        }
        // The instancing attributes sit where InstancedDrawer binds them.
        var vertex = LitShader.ReadResource("yeti_vertex.glsl");
        Assert.Contains($"layout(location = {InstancedDrawer.TransformLocation}) in mat4 instanceTransform", vertex);
        Assert.Contains($"layout(location = {InstancedDrawer.ColorLocation}) in vec4 instanceColor", vertex);
    }

    // ---------------------------------------------------------------- atlas allocation (M16 review)

    [Fact]
    public void A_failed_atlas_steps_down_and_retries_when_the_request_changes()
    {
        var allocator = new AtlasAllocator();
        var limit = 4096; // the "driver" accepts atlases up to this side
        var calls = new List<(int, int)>();
        bool Create(int w, int h)
        {
            calls.Add((w, h));
            return w <= limit && h <= limit;
        }

        // 2×2 tiles of 4096 = 8192 fails; the halving to 2048 fits.
        Assert.Equal(2048, allocator.Resolve(2, 2, 4096, 256, Create));
        Assert.Equal([(8192, 8192), (4096, 4096)], calls);

        // The same request next frame goes straight to what worked: no retry of the failing size.
        calls.Clear();
        Assert.Equal(2048, allocator.Resolve(2, 2, 4096, 256, Create));
        Assert.Equal([(4096, 4096)], calls);

        // A different request (a new resolution setting) tries again from the top.
        calls.Clear();
        Assert.Equal(1024, allocator.Resolve(2, 2, 1024, 256, Create));
        Assert.Equal([(2048, 2048)], calls);

        // Nothing fits: 0, remembered, so the next frame doesn't hammer the driver...
        limit = 0;
        calls.Clear();
        Assert.Equal(0, allocator.Resolve(1, 1, 1024, 256, Create));
        Assert.Equal([(1024, 1024), (512, 512), (256, 256)], calls);
        calls.Clear();
        Assert.Equal(0, allocator.Resolve(1, 1, 1024, 256, Create));
        Assert.Empty(calls);

        // ...but shadows aren't off for good: once the request changes and the driver recovers, it allocates.
        limit = 8192;
        Assert.Equal(2048, allocator.Resolve(1, 1, 2048, 256, Create));
        Assert.Equal(1024, allocator.Resolve(1, 1, 1024, 256, Create)); // and the old failed request works again too
    }

    [Fact]
    public void The_atlas_limit_is_the_driver_max_texture_size_with_a_fallback()
    {
        Assert.Equal(16384, ShadowMath.AtlasLimit(16384));
        Assert.Equal(4096, ShadowMath.AtlasLimit(4096));
        Assert.Equal(ShadowMath.DefaultMaxAtlasSize, ShadowMath.AtlasLimit(0)); // the query failed
        Assert.Equal(8192, ShadowMath.DefaultMaxAtlasSize);
    }
}
