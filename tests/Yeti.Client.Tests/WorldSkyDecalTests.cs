using System.Numerics;
using Yeti.Atmosphere;
using Yeti.Graphics;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// Window-free M18 logic: per-layer cull distances, the decal receiver split, sky maths, the time-of-day system, the
/// SSAO kernel, decal projection maths, and the decal pool's reuse without allocations.
/// </summary>
public class WorldSkyDecalTests
{
    // ---------------------------------------------------------------- distance culling

    [Fact]
    public void Layer_cull_distances_hide_far_items_on_that_layer_only()
    {
        var distances = new float[32];
        distances[3] = 50f; // small props
        var camera = Vector3.Zero;
        Assert.True(DistanceCulling.Visible(distances, 1u << 3, camera, new Vector3(49, 0, 0), 0.5f));
        Assert.True(DistanceCulling.Visible(distances, 1u << 3, camera, new Vector3(50.4f, 0, 0), 0.5f)); // its near side is inside
        Assert.False(DistanceCulling.Visible(distances, 1u << 3, camera, new Vector3(51, 0, 0), 0.5f));
        Assert.True(DistanceCulling.Visible(distances, 1u << 2, camera, new Vector3(5000, 0, 0), 0.5f)); // 0: no limit
        Assert.True(DistanceCulling.Visible(null, 1u << 3, camera, new Vector3(5000, 0, 0), 0.5f));
        Assert.True(DistanceCulling.Visible([10f], 1u << 3, camera, new Vector3(5000, 0, 0), 0.5f)); // past the array: no limit
        Assert.False(DistanceCulling.Visible([10f], 1u, camera, new Vector3(0, 0, 11), 0.5f));
    }

    [Fact]
    public void Camera_views_carry_the_cull_distances()
    {
        var distances = new[] { 0f, 25f };
        var view = CameraView.From3D(default, new Camera3D { LayerCullDistances = distances }, Matrix4x4.Identity, 800, 600);
        Assert.Same(distances, view.LayerCullDistances);
    }

    [Fact]
    public void Decal_receivers_are_moved_in_front_of_the_rest()
    {
        var items = new RenderItem3D[6];
        for (var i = 0; i < items.Length; i++) items[i] = new RenderItem3D { Sequence = i, LayerBit = 1u << (i % 3) };
        var receivers = (1u << 0) | (1u << 2);
        var split = Renderer3D.PartitionByLayer(items, receivers);
        Assert.Equal(4, split);
        for (var i = 0; i < items.Length; i++) Assert.Equal(i < split, (items[i].LayerBit & receivers) != 0);
        Assert.Equal(6, items.Select(i => i.Sequence).Distinct().Count());
    }

    // ---------------------------------------------------------------- sky

    [Fact]
    public void The_sky_takes_its_sun_from_the_light_or_its_own_direction()
    {
        var sky = new Sky { SunDirection = new Vector3(0, -1, 0) };
        var light = Vector3.Normalize(new Vector3(1, -1, 0));
        Assert.True(Vector3.Distance(-light, SkyMath.TowardsSun(sky, hasSun: true, light)) < 1e-6f);
        Assert.Equal(Vector3.UnitY, SkyMath.TowardsSun(sky, hasSun: false, light)); // no light: its own
        sky.SunFromLight = false;
        Assert.Equal(Vector3.UnitY, SkyMath.TowardsSun(sky, hasSun: true, light));
        Assert.Equal(MathF.Cos(1f * MathF.PI / 180f), SkyMath.SunCos(2f), 5); // radius = half the diameter
        Assert.Equal(SkyMath.SunCos(30f), SkyMath.SunCos(90f)); // clamped
    }

    [Fact]
    public void The_procedural_gradient_runs_ground_horizon_zenith()
    {
        var sky = new Sky { Zenith = new Color(0, 0, 200), Horizon = new Color(200, 200, 200), Ground = new Color(50, 40, 30) };
        Assert.Equal(sky.Zenith, sky.Gradient(Vector3.UnitY));
        Assert.Equal(sky.Horizon, sky.Gradient(Vector3.UnitX));
        Assert.Equal(sky.Ground, sky.Gradient(-Vector3.UnitY));
        var halfUp = sky.Gradient(new Vector3(1, 1, 0));
        Assert.True(halfUp.B > 190 && halfUp.R < 200 && halfUp.R > 0);
        Assert.True(default(Sky).Enabled == false && new Sky().Enabled);
    }

    [Fact]
    public void Below_the_horizon_the_sky_shows_the_fog_unless_turned_off()
    {
        // M20: infinitely far ground under fog is the fog colour, so a finite terrain seen from above meets it seamlessly.
        var fog = new Fog(new Color(255, 102, 0), 10f, 100f);
        Assert.True(new Sky().FogBelowHorizon);
        var below = SkyRenderer.FogBelowHorizon(new Sky(), fog);
        Assert.True(Vector4.Distance(new Vector4(1f, 0.4f, 0f, 1f), below) < 1e-5f, below.ToString());
        Assert.Equal(Vector4.Zero, SkyRenderer.FogBelowHorizon(new Sky(), null));
        Assert.Equal(Vector4.Zero, SkyRenderer.FogBelowHorizon(new Sky { FogBelowHorizon = false }, fog));
    }

    [Fact]
    public void Time_of_day_drives_the_sun_light_ambient_fog_and_sky()
    {
        var lighting = new Lighting { Fog = new Fog(Color.White, 10, 100) };
        using var test = TestApp.Create(app =>
        {
            app.AddSystem(Phase.Update, new TimeOfDaySystem(lighting), SystemOrder.Late + 100);
            app.AddSystem(Phase.Update, new SkyEnvironmentSystem(lighting), SystemOrder.Late + 101);
        });
        var sun = test.World.CreateEntity(new Transform3D(), new DirectionalLight(Color.White, 1f));
        var camera = test.World.CreateEntity(new Transform3D(), new Sky());
        var clock = test.World.CreateEntity(new TimeOfDay(12f));
        test.Step();

        var profile = DayCycleProfile.CreateDefault();
        var noon = DayCycle.Evaluate(profile, 12f);
        var forward = Vector3.Transform(-Vector3.UnitZ, sun.Get<Transform3D>().Rotation);
        Assert.True(Vector3.Distance(noon.SunDirection, forward) < 1e-4f);
        Assert.Equal(noon.SunColor, sun.Get<DirectionalLight>().Color);
        Assert.Equal(noon.SunIntensity, sun.Get<DirectionalLight>().Intensity);
        Assert.Equal(noon.AmbientSky, lighting.Ambient.Color);
        Assert.Equal(noon.AmbientGround, lighting.GroundAmbient!.Value.Color);
        Assert.Equal(noon.SkyHorizon, camera.Get<Sky>().Horizon);
        Assert.Equal(noon.SkyHorizon, lighting.Fog!.Value.Color); // the sky's horizon, through FogFromSky

        // The engine never moves the clock; the game does.
        Assert.Equal(12f, clock.Get<TimeOfDay>().Hours);
        clock.Get<TimeOfDay>().Hours = 0f;
        test.Step();
        Assert.Equal(0f, sun.Get<DirectionalLight>().Intensity);
        Assert.Equal(DayCycle.Evaluate(profile, 0f).SkyZenith, camera.Get<Sky>().Zenith);
    }

    // ---------------------------------------------------------------- SSAO kernel

    [Fact]
    public void The_ssao_kernel_is_a_seeded_hemisphere_spread_near_and_far()
    {
        var kernel = new Vector3[SsaoKernel.MaxSamples];
        SsaoKernel.Generate(kernel, SsaoKernel.Seed);
        foreach (var v in kernel)
        {
            Assert.True(v.Z >= 0f);
            Assert.True(v.Length() <= 1f + 1e-5f);
            Assert.True(v.Length() > 0f);
        }
        var again = new Vector3[SsaoKernel.MaxSamples];
        SsaoKernel.Generate(again, SsaoKernel.Seed);
        Assert.Equal(kernel, again); // deterministic

        // Any prefix mixes near and far samples (16 of them reach out past half the radius and stay within a tenth).
        var prefix = kernel.AsSpan(0, 16).ToArray();
        Assert.Contains(prefix, v => v.Length() < 0.35f);
        Assert.Contains(prefix, v => v.Length() > 0.5f);
        Assert.Equal(0.5f, SsaoKernel.Reverse(1, 64));
        Assert.Equal(0.25f, SsaoKernel.Reverse(2, 64));

        var noise = new Vector2[16];
        SsaoKernel.Noise(noise, 5);
        foreach (var n in noise) Assert.Equal(1f, n.Length(), 4);
    }

    // ---------------------------------------------------------------- decals

    [Fact]
    public void A_decal_box_projects_points_on_its_surface_to_image_coordinates()
    {
        var world = DecalMath.World(new Vector3(2, 0, 3), Vector3.UnitY, 0f, new Vector2(2f, 1f), 0.5f);
        Assert.True(Matrix4x4.Invert(world, out var inverse));
        Assert.True(DecalMath.Project(inverse, new Vector3(2, 0, 3), out var uv, out var depth));
        Assert.Equal(new Vector2(0.5f, 0.5f), uv);
        Assert.Equal(0f, depth, 5);
        Assert.False(DecalMath.Project(inverse, new Vector3(2, 0.3f, 3), out _, out _)); // above the 0.5 m depth
        Assert.True(DecalMath.Project(inverse, new Vector3(2, -0.2f, 3), out _, out _));

        // Width 2 along local X, height 1 along local Z: the corners of the image.
        var x = Vector3.Normalize(new Vector3(world.M11, world.M12, world.M13));
        var z = Vector3.Normalize(new Vector3(world.M31, world.M32, world.M33));
        Assert.True(DecalMath.Project(inverse, new Vector3(2, 0, 3) + x * 0.99f + z * 0.49f, out uv, out _));
        Assert.True(uv.X > 0.99f && uv.Y > 0.98f);
        Assert.False(DecalMath.Project(inverse, new Vector3(2, 0, 3) + x * 1.01f, out _, out _));
        Assert.Equal(0f, Vector3.Dot(x, Vector3.UnitY), 5); // the image lies on the surface

        // Rotation turns the image around the normal; a wall decal projects along -normal.
        var turned = DecalMath.World(Vector3.Zero, Vector3.UnitY, MathF.PI / 2, Vector2.One, 0.5f);
        Assert.True(Vector3.Distance(Vector3.Normalize(new Vector3(turned.M11, turned.M12, turned.M13)),
            Vector3.Transform(x, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2))) < 1e-5f);
        var wall = DecalMath.World(new Vector3(0, 1, 5), Vector3.UnitZ, 0f, Vector2.One, 0.4f);
        Matrix4x4.Invert(wall, out var wallInverse);
        Assert.True(DecalMath.Project(wallInverse, new Vector3(0.3f, 1.2f, 4.9f), out _, out depth));
        Assert.True(depth < 0f); // behind the centre, along the projection
        Assert.True(DecalMath.Radius(world) >= new Vector3(1f, 0.25f, 0.5f).Length());
    }

    [Fact]
    public void Decals_fade_on_steep_surfaces()
    {
        var cosines = DecalMath.AngleFadeCosines(60f, 80f);
        Assert.Equal(1f, DecalMath.AngleFade(Vector3.UnitY, Vector3.UnitY, cosines), 5);
        Assert.Equal(1f, DecalMath.AngleFade(new Vector3(0, 1, 0.5f), Vector3.UnitY, cosines), 5); // 27°
        Assert.Equal(0f, DecalMath.AngleFade(Vector3.UnitX, Vector3.UnitY, cosines), 5); // a wall
        Assert.Equal(0f, DecalMath.AngleFade(-Vector3.UnitY, Vector3.UnitY, cosines), 5); // facing away
        var between = DecalMath.AngleFade(new Vector3(MathF.Sin(1.22f), MathF.Cos(1.22f), 0), Vector3.UnitY, cosines); // 70°
        Assert.InRange(between, 0.05f, 0.95f);
    }

    [Fact]
    public void The_decal_pool_recycles_the_oldest_and_handles_go_stale()
    {
        var decals = new Decals(capacity: 3);
        var a = decals.Spawn(new DecalSpawn(new Vector3(1, 0, 0), Vector3.UnitY, default));
        var b = decals.Spawn(new DecalSpawn(new Vector3(2, 0, 0), Vector3.UnitY, default));
        var c = decals.Spawn(new DecalSpawn(new Vector3(3, 0, 0), Vector3.UnitY, default));
        Assert.Equal(3, decals.Count);
        var d = decals.Spawn(new DecalSpawn(new Vector3(4, 0, 0), Vector3.UnitY, default)); // full: a goes
        Assert.Equal(3, decals.Count);
        Assert.False(decals.IsAlive(a));
        Assert.True(decals.IsAlive(b) && decals.IsAlive(c) && decals.IsAlive(d));
        Assert.False(decals.Remove(a));
        Assert.True(decals.Remove(b));
        Assert.Equal(2, decals.Count);
        var e = decals.Spawn(new DecalSpawn()); // reuses b's slot with a new generation
        Assert.False(decals.IsAlive(b));
        Assert.True(decals.IsAlive(e));
        decals.Clear();
        Assert.Equal(0, decals.Count);
        Assert.False(default(DecalHandle).IsValid);
    }

    [Fact]
    public void Pooled_decals_expire_fade_out_and_allocate_nothing()
    {
        var decals = new Decals(capacity: 64);
        var spawn = new DecalSpawn(Vector3.Zero, Vector3.UnitY, default) { Lifetime = 2f, FadeOut = 1f };
        var handle = decals.Spawn(spawn);
        decals.Update(1.5f);
        var entry = decals.Entries[0];
        Assert.Equal(0.5f, Decals.CurrentOpacity(entry), 4); // half way through the last second
        decals.Update(0.6f);
        Assert.False(decals.IsAlive(handle));
        Assert.Equal(0, decals.Count);

        // Footprints: spawning into a full pool and aging it, frame after frame, without allocating.
        var step = new DecalSpawn(new Vector3(1, 0, 2), Vector3.UnitY, default) { Lifetime = 0.5f, Rotation = 0.3f };
        Action frame = () =>
        {
            for (var i = 0; i < 100; i++) decals.Spawn(step);
            decals.Update(0.016f);
        };
        frame();
        Yeti.Testing.Allocations.AssertNone(frame);
        Assert.Equal(64, decals.Count);
    }
}
