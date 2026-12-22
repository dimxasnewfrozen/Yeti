using System.Numerics;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Terrains;

namespace Yeti.Client.Tests;

/// <summary>
/// M22 S7 (D-076): foliage layers without a GPU. The placement rules (seeded stratified jitter, density map, terrain
/// layer, height and slope), the ring of tiles, the wind and interaction math, the settings and quality tiers, the
/// GL fallback, and the GPU path's compute passes, Hi-Z build and indirect draws on the <see cref="RecordingDevice"/>,
/// validated against the SDL3 rules.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public sealed class FoliageTests
{
    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    private static readonly GpuCaps GlLike = new(16384, 8, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true);

    /// <summary>A 32 m terrain of 33×33 samples with gentle hills and one steep bank along x &gt; 24.</summary>
    internal static TerrainData Hills()
    {
        var data = new TerrainData(33, 33, new Vector2(32), 40f, chunkSize: 16);
        for (var z = 0; z < 33; z++)
            for (var x = 0; x < 33; x++)
                data.SetHeight(x, z, 5f + MathF.Sin(x * 0.3f) * 0.8f + MathF.Cos(z * 0.25f) * 0.6f + (x > 24 ? (x - 24) * 2.5f : 0f));
        data.MarkHeightsChanged();
        return data;
    }

    /// <summary>A layer state with one prototype (a 0.5 m sphere, one level) on <paramref name="data"/>, as the kind resolves it.</summary>
    internal static FoliageLayerState Layer(TerrainData data, float density = 2f, float ring = 12f, uint seed = 7, float slopeMax = 35f)
    {
        var state = new FoliageLayerState { OnGpu = true, Terrain = data, Ring = ring, Density = density, ProtoCount = 1 };
        var rules = state.Rules;
        rules.Terrain = data;
        rules.TileSize = 8f;
        rules.Seed = seed;
        rules.Set(new ScatterBrushSettings { Density = density, SlopeMax = slopeMax, ScaleMin = 0.8f, ScaleMax = 1.2f, AlignToNormal = 0.3f, Offset = -0.05f }, 1f);
        Assert.True(rules.SetWeights([new FoliagePrototype()]));
        var p = state.Protos[0];
        p.Valid = true;
        p.Source = new FoliagePrototype();
        p.Bounds = new ScatterBounds
        {
            Valid = true, Center = new Vector3(0, 0.5f, 0), Radius = 0.5f, DrawDistance = float.PositiveInfinity, DrawDistanceSquared = float.PositiveInfinity,
            FadeStart = float.PositiveInfinity,
        };
        p.MeshLevels = 1;
        p.SlotCount = 1;
        p.Share = 1f;
        return state;
    }

    /// <summary>The instances the CPU path draws for an eye: every ring tile filled, then the per-instance ring and exclusions.</summary>
    internal static List<Matrix4x4> CpuInstances(FoliageLayerState state, Vector3 eye)
    {
        var result = new List<Matrix4x4>();
        var rules = state.Rules;
        var (gx, gz, cx, cz) = FoliageMath.Grid(eye, state.Ring, rules.TileSize);
        var tile = new FoliageTile();
        for (var z = gz; z < gz + cz; z++)
            for (var x = gx; x < gx + cx; x++)
            {
                if (!FoliageMath.TileInRing(x, z, rules.TileSize, eye, state.Ring)) continue;
                FoliageKind3D.Fill(tile, rules, x, z);
                for (var i = 0; i < tile.Count; i++)
                {
                    var w = tile.Worlds[i];
                    if (Vector2.Distance(new Vector2(w.M41, w.M43), new Vector2(eye.X, eye.Z)) > state.Ring) continue;
                    if (FoliageMath.Excluded(state.ExclusionSpan, new Vector2(w.M41, w.M43))) continue;
                    result.Add(w);
                }
            }
        return result;
    }

    // ---------------------------------------------------------------- placement

    [Fact]
    public void The_candidate_hash_is_fixed_and_seeded()
    {
        Assert.Equal(FoliageMath.CandidateHash(7, -3, 4, 11), FoliageMath.CandidateHash(7, -3, 4, 11));
        Assert.NotEqual(FoliageMath.CandidateHash(7, -3, 4, 11), FoliageMath.CandidateHash(8, -3, 4, 11));
        Assert.NotEqual(FoliageMath.CandidateHash(7, -3, 4, 11), FoliageMath.CandidateHash(7, 4, -3, 11));
        // The exact bits: the GLSL twin (foliage_place.comp) must give the same.
        Assert.Equal(0x688990C0u, FoliageMath.Hash(1u)); // lowbias32, computed independently
        Assert.Equal(0xF5E71C96u, FoliageMath.Hash(0x12345678u));
        var r = FoliageMath.Random(12345u, 3);
        Assert.InRange(r, 0f, 1f - 1f / 16777216f);
    }

    [Fact]
    public void Cells_and_acceptance_reach_the_density_and_thin_evenly()
    {
        // 2 per m² on 8 m tiles: 128 per tile, a 12×12 grid kept at 128/144.
        Assert.Equal(12, FoliageMath.Cells(2f, 8f, 1f));
        Assert.Equal(128f / 144f, FoliageMath.Acceptance(2f, 8f, 1f, 12), 5);
        // A lower quality scale keeps the grid (no reshuffle) and keeps fewer; a higher one grows it.
        Assert.Equal(12, FoliageMath.Cells(2f, 8f, 0.5f));
        Assert.Equal(64f / 144f, FoliageMath.Acceptance(2f, 8f, 0.5f, 12), 5);
        Assert.Equal(14, FoliageMath.Cells(2f, 8f, 1.5f));
        Assert.Equal(1, FoliageMath.Cells(0f, 8f, 1f));
        Assert.Equal(FoliageMath.MaxCells, FoliageMath.Cells(1e6f, 8f, 1f));

        var data = new TerrainData(65, 65, new Vector2(64), 10f);
        var state = Layer(data, density: 2f, ring: 30f);
        var placed = CpuInstances(state, new Vector3(32, 0, 32));
        var expected = MathF.PI * 30f * 30f * 2f;
        Assert.InRange(placed.Count, expected * 0.9f, expected * 1.1f);
    }

    [Fact]
    public void Placement_is_deterministic_and_follows_the_height_slope_and_density_rules()
    {
        var data = Hills();
        var a = CpuInstances(Layer(data), new Vector3(16, 0, 16));
        var b = CpuInstances(Layer(data), new Vector3(16, 0, 16));
        Assert.Equal(a, b);
        Assert.NotEqual(a, CpuInstances(Layer(data, seed: 8), new Vector3(16, 0, 16)));
        Assert.NotEmpty(a);
        foreach (var m in a)
        {
            // On the ground (the offset sinks it 5 cm along its up axis), never on the steep bank.
            var ground = data.SampleHeight(m.M41, m.M43);
            Assert.InRange(m.M42, ground - 0.07f, ground);
            Assert.True(ScatterPlacement.SlopeDegrees(data.SampleNormal(m.M41, m.M43)) <= 36f); // 35 where it was tested, before the offset moved it a little
            var scale = new Vector3(m.M11, m.M12, m.M13).Length();
            Assert.InRange(scale, 0.8f, 1.2f);
        }
        Assert.Contains(a, m => m.M41 > 24f == false);

        // A height window, a density map and a terrain layer each keep a subset.
        var high = Layer(data);
        var rules = new ScatterBrushSettings { Density = 2f, SlopeMax = 35f, ScaleMin = 0.8f, ScaleMax = 1.2f, AlignToNormal = 0.3f, Offset = -0.05f, HeightMin = 5.2f };
        high.Rules.Set(rules, 1f);
        var highOnes = CpuInstances(high, new Vector3(16, 0, 16));
        Assert.InRange(highOnes.Count, 1, a.Count - 1);
        Assert.All(highOnes, m => Assert.True(m.M42 >= 5.2f - 0.06f));

        var mapped = Layer(data);
        var map = new FoliageDensityMap(4, 4, Vector2.Zero, new Vector2(32));
        map.Fill((x, _) => x < 2 ? 0f : 1f);
        mapped.Rules.Map = map;
        var right = CpuInstances(mapped, new Vector3(16, 0, 16));
        Assert.InRange(right.Count, 1, a.Count - 1);
        Assert.All(right, m => Assert.True(m.M41 > 12f, $"{m.M41}")); // the map is 0 left of x = 12 (texel centres at 4, 12, 20, 28)

        var layered = Layer(data);
        for (var z = 0; z < data.SplatDepth; z++)
            for (var x = 0; x < data.SplatWidth; x++) data.SetWeight(x, z, 1, (byte)(z < data.SplatDepth / 2 ? 255 : 0));
        layered.Rules.SplatLayer = 1;
        var near = CpuInstances(layered, new Vector3(16, 0, 16));
        Assert.InRange(near.Count, 1, a.Count - 1);
        Assert.All(near, m => Assert.True(m.M43 < 17f, $"{m.M43}"));
    }

    [Fact]
    public void Exclusions_and_the_ring_clear_instances()
    {
        var data = new TerrainData(65, 65, new Vector2(64), 10f);
        var state = Layer(data, ring: 20f);
        var eye = new Vector3(32, 3, 32);
        var all = CpuInstances(state, eye);
        Assert.All(all, m => Assert.True(Vector2.Distance(new Vector2(m.M41, m.M43), new Vector2(32, 32)) <= 20f));
        state.Exclusions[0] = new Vector4(32, 0, 32, 5f);
        state.ExclusionCount = 1;
        var cleared = CpuInstances(state, eye);
        Assert.True(cleared.Count < all.Count);
        Assert.All(cleared, m => Assert.True(Vector2.Distance(new Vector2(m.M41, m.M43), new Vector2(32, 32)) >= 5f));
        Assert.True(FoliageMath.TileInRing(3, 3, 8f, eye, 1f));
        Assert.False(FoliageMath.TileInRing(0, 0, 8f, eye, 10f));
        Assert.Equal((1, 1, 6, 6), FoliageMath.Grid(eye, 20f, 8f));
    }

    [Fact]
    public void The_density_map_samples_between_texel_centres_and_is_zero_outside()
    {
        var map = new FoliageDensityMap(2, 2, new Vector2(10, 20), new Vector2(4, 4));
        map.Set(0, 0, 0f);
        map.Set(1, 0, 1f);
        map.Set(0, 1, 0f);
        map.Set(1, 1, 1f);
        Assert.Equal(0f, map.Sample(new Vector2(11, 21)));
        Assert.Equal(1f, map.Sample(new Vector2(13, 21)));
        Assert.Equal(0.5f, map.Sample(new Vector2(12, 22)), 4);
        Assert.Equal(0f, map.Sample(new Vector2(9, 21)));
        map.Set(1, 1, 7f);
        Assert.Equal(1f, map.Get(1, 1)); // clamped
        Assert.Equal(5, map.Revision);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FoliageDensityMap(1, 4, Vector2.Zero, Vector2.One));
        Assert.Throws<ArgumentOutOfRangeException>(() => map.Set(2, 0, 1f));
    }

    // ---------------------------------------------------------------- wind and interaction

    [Fact]
    public void Wind_bends_from_the_root_with_the_square_of_the_height_and_by_the_stiffness()
    {
        Assert.Equal(0f, FoliageWind.Bend(0f, 1f));
        Assert.Equal(0.25f, FoliageWind.Bend(0.5f, 1f));
        Assert.Equal(1f, FoliageWind.Bend(3f, 1f));
        var settings = new FoliageSettings { WindDirection = new Vector2(1, 0), WindStrength = 0.2f, GustStrength = 0f };
        var (wind, wave, gust) = FoliageWind.Uniforms(settings, 1.3f);
        Assert.Equal(new Vector4(1, 0, 0.2f, 1.3f), wind);
        var grass = FoliageWind.Offset(new Vector3(2, 0, 5), wind, wave, gust, response: 1f, maxBend: 1f, [], []);
        var tree = FoliageWind.Offset(new Vector3(2, 0, 5), wind, wave, gust, response: 0.1f, maxBend: 1f, [], []);
        Assert.Equal(0f, grass.Y);
        Assert.InRange(grass.X, 0.2f * 0.3f - 1e-5f, 0.2f + 1e-5f); // 0.65 ± 0.35 of the strength, along the wind
        Assert.Equal(grass.X * 0.1f, tree.X, 5);
        // No wind: no offset.
        var calm = FoliageWind.Uniforms(new FoliageSettings { WindDirection = Vector2.Zero }, 1f);
        Assert.Equal(Vector2.Zero, FoliageWind.Offset(Vector3.Zero, calm.Wind, calm.Wave, calm.GustNumber, 1f, 1f, [], []));
    }

    [Fact]
    public void Interactors_push_away_smoothly_within_their_radius_and_the_bend_is_capped()
    {
        var calm = FoliageWind.Uniforms(new FoliageSettings { WindDirection = Vector2.Zero }, 0f);
        Vector4[] at = [new Vector4(0, 0, 0, 2f)];
        float[] strength = [0.6f];
        Vector2 Push(Vector3 root, float maxBend = 1f) => FoliageWind.Offset(root, calm.Wind, calm.Wave, calm.GustNumber, 1f, maxBend, at, strength);
        var near = Push(new Vector3(0.5f, 0, 0));
        var far = Push(new Vector3(1.5f, 0, 0));
        Assert.True(near.X > far.X && far.X > 0f); // away (+X), stronger nearer
        Assert.Equal(0f, near.Y, 5);
        Assert.Equal(Vector2.Zero, Push(new Vector3(2.5f, 0, 0)));
        Assert.True(Push(new Vector3(0, 0, -0.5f)).Y < 0f);
        Assert.Equal(0.1f, Push(new Vector3(0.1f, 0, 0), maxBend: 0.1f).Length(), 4);
    }

    [Fact]
    public void Interactors_leave_trails_that_recover_smoothly()
    {
        Assert.Equal(1f, FoliageInteraction.Recovery(0f, 1.5f));
        Assert.Equal(0.5f, FoliageInteraction.Recovery(0.75f, 1.5f), 4);
        Assert.Equal(0f, FoliageInteraction.Recovery(1.5f, 1.5f));
        Assert.Equal(0f, FoliageInteraction.Recovery(0f, 0f));

        var interaction = new FoliageInteraction();
        void Step(Vector3 at, float dt = 0.1f)
        {
            interaction.Begin(dt, 1f);
            interaction.Add(1, at, 1f, 0.5f, 1f);
            interaction.End(1f);
        }
        Step(Vector3.Zero);
        Assert.Equal(1, interaction.Count);
        Step(new Vector3(0.3f, 0, 0)); // less than half its radius: no footprint yet
        Assert.Equal(1, interaction.Count);
        Step(new Vector3(0.8f, 0, 0)); // the old spot becomes a footprint
        Assert.Equal(2, interaction.Count);
        Assert.Equal(new Vector4(0.8f, 0, 0, 1f), interaction.Circles[0]); // the live one first
        Assert.Equal(new Vector4(0, 0, 0, 1f), interaction.Circles[1]);
        Assert.Equal(0.5f, interaction.Strengths[1], 4); // fresh
        for (var i = 0; i < 5; i++) Step(new Vector3(0.8f, 0, 0));
        Assert.InRange(interaction.Strengths[1], 0.01f, 0.4f); // fading
        for (var i = 0; i < 6; i++) Step(new Vector3(0.8f, 0, 0));
        Assert.Equal(1, interaction.Count); // recovered
        Assert.Equal(0, interaction.TrailCount);

        // Gone interactors are forgotten; at most 32 circles.
        interaction.Begin(0.1f, 1f);
        for (var i = 0; i < 40; i++) interaction.Add(100 + i, new Vector3(i, 0, 0), 1f, 0.5f, 1f);
        interaction.End(1f);
        Assert.Equal(FoliageSettings.MaxInteractors, interaction.Count);
    }

    // ---------------------------------------------------------------- settings and tiers

    [Fact]
    public void Settings_document_their_defaults_and_reject_out_of_range_values()
    {
        var s = new FoliageSettings();
        Assert.Equal((524_288, true, true, 1f, 1f, 80f, 64, 1.5f), (s.MaxGpuInstances, s.HiZCulling, s.WindowCamerasUsePostBuffer, s.Density, s.DistanceScale,
            s.DefaultDistance, s.CpuTilesPerFrame, s.InteractionRecovery));
        Assert.Equal((0.12f, 0.18f, 0.9f), (s.WindStrength, s.GustStrength, s.MaxBend));
        Assert.Equal(1f, s.HiZMinRadius);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.HiZMinRadius = -1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.MaxGpuInstances = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.MaxGpuInstances = FoliageSettings.MaxGpuInstanceLimit + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Density = 5f);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.DistanceScale = 0f);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.DefaultDistance = 0f);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.CpuTilesPerFrame = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.InteractionRecovery = 31f);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.WindStrength = -1f);

        var layer = new FoliageLayer();
        Assert.Equal((FoliagePlacement.Cpu, 1u, 8f, -1, false, 0f), (layer.Placement, layer.Seed, layer.TileSize, layer.TerrainLayer, layer.CastShadows, layer.Distance));
        var proto = new FoliagePrototype();
        Assert.Equal((1f, 1f, 0f), (proto.Weight, proto.Stiffness, proto.BendHeight));
        Assert.Equal((1f, 0.6f), (new FoliageInteractor().Radius, new FoliageInteractor().Strength));
        Assert.Equal((2f, uint.MaxValue), (new FoliageExclusion().Radius, new FoliageExclusion().Mask));
    }

    [Fact]
    public void Quality_tiers_set_the_gpu_budget_density_and_distance()
    {
        Assert.Equal([0, 0, 524_288, 1_048_576], QualityTiers.Defaults.Select(t => t.GpuFoliageInstances));
        Assert.Equal([0.4f, 0.7f, 1f, 1.25f], QualityTiers.Defaults.Select(t => t.FoliageDensity));
        Assert.Equal([0.6f, 0.8f, 1f, 1.25f], QualityTiers.Defaults.Select(t => t.FoliageDistance));
        var quality = new RenderQuality();
        Assert.Equal((int.MaxValue, 1f, 1f), (quality.MaxGpuFoliageInstances, quality.FoliageDensity, quality.FoliageDistance));
        quality.Apply(QualityTiers.Defaults[3]);
        Assert.Equal((1_048_576, 1.25f, 1.25f), (quality.MaxGpuFoliageInstances, quality.FoliageDensity, quality.FoliageDistance));
        quality.Reset();
        Assert.Equal((int.MaxValue, 1f, 1f), (quality.MaxGpuFoliageInstances, quality.FoliageDensity, quality.FoliageDistance));

        using var device = new RecordingDevice { Caps = Sdl3Like };
        var gpu = new GpuFoliage(new FoliageSettings { MaxGpuInstances = 1000 }) { DeviceSource = () => device, Quality = new RenderQuality { MaxGpuFoliageInstances = 500 } };
        Assert.Equal(500, gpu.Budget);
        Assert.True(gpu.Available);
        gpu.Quality.Apply(QualityTiers.Defaults[1]); // Medium: none on the GPU
        Assert.False(gpu.Available);
    }

    // ---------------------------------------------------------------- where it runs

    [Fact]
    public void Gpu_and_auto_layers_use_the_gpu_where_it_has_compute_and_a_forced_one_warns_once_on_gl()
    {
        var warnings = new List<string>();
        using var sdl3 = new RecordingDevice { Caps = Sdl3Like };
        var gpu = new GpuFoliage(new FoliageSettings()) { DeviceSource = () => sdl3 };
        var warned = false;
        Assert.True(FoliageKind3D.Decide(FoliagePlacement.Gpu, gpu, ref warned, warnings.Add));
        Assert.True(FoliageKind3D.Decide(FoliagePlacement.Auto, gpu, ref warned, warnings.Add));
        Assert.False(FoliageKind3D.Decide(FoliagePlacement.Cpu, gpu, ref warned, warnings.Add));
        Assert.Empty(warnings);

        using var gl = new RecordingDevice { Caps = GlLike };
        var glGpu = new GpuFoliage(new FoliageSettings()) { DeviceSource = () => gl };
        Assert.False(glGpu.Available);
        Assert.False(FoliageKind3D.Decide(FoliagePlacement.Auto, glGpu, ref warned, warnings.Add));
        Assert.Empty(warnings); // Auto: quietly
        Assert.False(FoliageKind3D.Decide(FoliagePlacement.Gpu, glGpu, ref warned, warnings.Add));
        Assert.False(FoliageKind3D.Decide(FoliagePlacement.Gpu, glGpu, ref warned, warnings.Add));
        Assert.Single(warnings);
        Assert.Contains("no compute", warnings[0], StringComparison.Ordinal);

        // On GL nothing is recorded.
        var cmd = gl.BeginFrame(64, 64)!;
        Assert.False(glGpu.Prepare(cmd, [Layer(Hills())], null, null, null));
        gl.EndFrame(cmd);
        Assert.DoesNotContain(gl.Commands, c => c.Kind == RecordedKind.BeginComputePass);
        Assert.Empty(gl.Validate());
    }

    [Fact]
    public void Gathering_the_layers_each_frame_allocates_nothing()
    {
        // FoliageKind passes its List as IReadOnlyList: a foreach over the interface would box the enumerator every frame.
        using var gl = new RecordingDevice { Caps = GlLike };
        var gpu = new GpuFoliage(new FoliageSettings()) { DeviceSource = () => gl };
        IReadOnlyList<FoliageLayerState> layers = new List<FoliageLayerState> { Layer(Hills()), Layer(Hills()) };
        var cmd = gl.BeginFrame(64, 64)!;
        Action prepare = () => gpu.Prepare(cmd, layers, null, null, null);
        prepare(); // warm up
        Yeti.Testing.Allocations.AssertNone(prepare);
        gl.EndFrame(cmd);
    }

    // ---------------------------------------------------------------- the GPU path, recorded

    private static GpuFoliage.View ViewFor(Vector3 eye, int camera = 5)
    {
        var view = Matrix4x4.CreateLookAt(eye, eye + new Vector3(1, -0.3f, 0.2f), Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 200f);
        return new GpuFoliage.View
        {
            Camera = camera, Eye = eye, ViewProjection = view * projection, ProjScale = MathF.Abs(projection.M22), LodEnabled = true, ForceLevel = -1, LodBias = 1f,
        };
    }

    [Fact]
    public void Gpu_foliage_hands_the_shadow_distance_to_the_placement_kernel()
    {
        var proto = new FoliageProto { SlotCount = 2, MeshLevels = 1 };
        proto.Thresholds[4] = 0.5f;
        proto.Bounds = new ScatterBounds { DrawDistance = 80f, ShadowDistance = ScatterBounds.ShadowReach(30f, 80f) };
        Assert.Equal(new Vector4(0.5f, 2, 1, 30f), GpuFoliage.ThresholdsB(proto));
        proto.Bounds.ShadowDistance = 0f; // as far as drawn
        Assert.Equal(80f, GpuFoliage.ThresholdsB(proto).W);
        proto.Bounds.DrawDistance = float.PositiveInfinity;
        Assert.Equal(1e30f, GpuFoliage.ThresholdsB(proto).W);
    }

    [Fact]
    public void A_camera_records_reset_place_and_args_passes_and_the_lists_draw_indirect()
    {
        using var device = new RecordingDevice { Caps = Sdl3Like };
        {
            var settings = new FoliageSettings();
            var gpu = new GpuFoliage(settings) { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
            var trees = Layer(Hills(), density: 0.5f);
            trees.Protos[0].Casts = true;
            var grass = Layer(Hills(), density: 20f);
            grass.Protos[0].SlotCount = 2; // a mesh level (no mesh here: no draw) and an impostor (the quad: one draw)
            var quad = new MeshGpu { VertexCount = 4, IndexCount = 6, IndexFormat = IndexFormat.UInt16 };

            var cmd = device.BeginFrame(64, 64)!;
            Assert.True(gpu.Prepare(cmd, [trees, grass], quad, null, null));
            // Slots: the trees' camera and shadow lists, the grass's camera list; each at least 64, at most the estimate.
            Assert.Equal(4, gpu.Slots.Length);
            Assert.Equal(1, gpu.DrawCount);
            Assert.Equal((0, 1, 2), (trees.Protos[0].CameraSlot, trees.Protos[0].ShadowSlot, grass.Protos[0].CameraSlot));
            Assert.Equal(-1, grass.Protos[0].ShadowSlot);
            Assert.Equal(gpu.Slots[0].Capacity, gpu.Slots[1].Capacity);
            Assert.True(gpu.Slots[2].Capacity > gpu.Slots[0].Capacity);
            Assert.Equal(gpu.Slots[0].Capacity + gpu.Slots[1].Capacity, gpu.Slots[2].Base);
            Assert.Equal(3, gpu.Cull(cmd, ViewFor(new Vector3(4, 8, 16))));
            Assert.False(gpu.LastHiZ);
            Assert.True(gpu.Candidates > 0);
            device.EndFrame(cmd);
            Assert.Equal(["foliage reset", "foliage place", "foliage args"],
                device.Commands.Where(c => c.Kind == RecordedKind.BeginComputePass).Select(c => c.Text));
            Assert.Equal(2, device.Commands.Count(c => c.Kind == RecordedKind.Dispatch && c.Frame == 0) - 2); // place: one dispatch per layer
            Assert.Empty(device.Validate());

            // The budget shares itself out.
            settings.MaxGpuInstances = 1000;
            cmd = device.BeginFrame(64, 64)!;
            Assert.True(gpu.Prepare(cmd, [trees, grass], quad, null, null));
            Assert.InRange(gpu.Capacity, 64 * 4, 1000 + 64 * 4);
            device.EndFrame(cmd);
            settings.MaxGpuInstances = FoliageSettings.DefaultGpuInstances;

            // Drawing a list: the instance stream is the slot's range of the instance buffer, the count comes from its arguments.
            const string vertex = """
                #version 330
                #include "yeti_vertex.glsl"
                in vec3 vertexPosition;
                void main() { vec4 world = yetiModelMatrix() * vec4(vertexPosition, 1.0); gl_Position = yetiClipPosition(vertexPosition, world.xyz); }
                """;
            const string fragment = """
                #version 330
                uniform vec4 colDiffuse;
                out vec4 finalColor;
                void main() { finalColor = colDiffuse; }
                """;
            var program = GpuProgram.Compile(device, vertex, fragment, "", "instanced", out var log) ?? throw new InvalidOperationException(log);
            quad.Streams[0] = device.CreateBuffer(new BufferDesc(4 * 12, BufferUsage.Vertex));
            quad.Indices = device.CreateBuffer(new BufferDesc(12, BufferUsage.Index));
            var draws = new MeshDraw();
            cmd = device.BeginFrame(64, 64)!;
            Assert.True(gpu.Prepare(cmd, [trees, grass], quad, null, null));
            gpu.Cull(cmd, ViewFor(new Vector3(4, 8, 16)));
            var target = new RectI(0, 0, 64, 64);
            var state = ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(4, 8, 16), new Vector3(10, 5, 16), Vector3.UnitY),
                Matrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 200f), false, device.Conventions, target, null);
            Assert.True(draws.BeginCamera(device, default, default, target, state, true, Color.Black));
            var source = gpu.Source(grass.Protos[0].CameraSlot + 1);
            Assert.Equal(1, draws.DrawInstancedIndirect(quad, program, Color.White, [], false, source.Instances, source.Args));
            draws.EndCamera();
            device.EndFrame(cmd);
            var indirect = Assert.Single(device.Commands, c => c.Kind == RecordedKind.DrawIndexedIndirect);
            Assert.Equal(gpu.Buffers.Args, indirect.Slices[0].Buffer);
            Assert.Equal(0, indirect.Slices[0].Offset); // the only draw entry
            var stream = device.Commands.Last(c => c.Kind == RecordedKind.BindVertexBuffers);
            Assert.Equal(gpu.Buffers.Instances, stream.Slices[0].Buffer);
            Assert.Equal(gpu.Slots[3].Base * GpuFoliage.InstanceStride, stream.Slices[0].Offset);
            Assert.Empty(device.Validate());
        }
    }

    [Fact]
    public void A_captured_depth_builds_a_six_level_hi_z_pyramid_the_next_frame()
    {
        using var device = new RecordingDevice { Caps = Sdl3Like };
        var gpu = new GpuFoliage(new FoliageSettings()) { DeviceSource = () => device, Warning = m => Assert.Fail(m) };
        var layer = Layer(Hills(), density: 4f);
        var color = device.CreateTexture(new TextureDesc(200, 120, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var depth = device.CreateTexture(new TextureDesc(200, 120, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var target = new RectI(0, 0, 200, 120);
        var view = ViewFor(new Vector3(4, 8, 16));
        var state = ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(4, 8, 16), new Vector3(10, 5, 16), Vector3.UnitY),
            Matrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 200f), true, device.Conventions, target, null);
        var draws = new MeshDraw();
        for (var frame = 0; frame < 2; frame++)
        {
            var cmd = device.BeginFrame(200, 120)!;
            Assert.True(gpu.Prepare(cmd, [layer], null, null, null));
            gpu.Cull(cmd, view);
            Assert.Equal(frame == 1, gpu.LastHiZ);
            Assert.True(draws.BeginCamera(device, color, depth, target, state, true, Color.Black));
            gpu.CaptureDepth(device, draws, view.Camera);
            draws.EndCamera();
            device.EndFrame(cmd);
        }
        Assert.Equal((50, 30), gpu.HiZSize(0));
        Assert.Equal((1, 1), gpu.HiZSize(5));
        var passes = device.Commands.Where(c => c.Kind == RecordedKind.BeginComputePass && c.Frame == 1).Select(c => c.Text).ToList();
        Assert.Equal(["foliage hi-z 0", "foliage hi-z 1", "foliage hi-z 2", "foliage hi-z 3", "foliage hi-z 4", "foliage hi-z 5", "foliage reset", "foliage place",
            "foliage args"], passes);
        Assert.Empty(device.Validate());

        // Another camera has no depth of its own: no Hi-Z.
        var cmd2 = device.BeginFrame(200, 120)!;
        gpu.Prepare(cmd2, [layer], null, null, null);
        gpu.Cull(cmd2, view with { Camera = 99 });
        Assert.False(gpu.LastHiZ);
        device.EndFrame(cmd2);
        Assert.Empty(device.Validate());
    }

    [Fact]
    public void The_kernels_and_foliage_programs_compile_on_the_recording_device()
    {
        using var device = new RecordingDevice { Caps = Sdl3Like };
        foreach (var file in GpuFoliage.KernelFiles)
            Assert.True(device.CreateComputeShader(new ComputeShaderDesc(GpuFoliage.PrepareKernel(file, device.Conventions), file)).Ok, file);
        var defines = new Lighting().FreezeDefines();
        var vert = LitShader.ReadResource(FoliagePrograms.VertexFile);
        var lit = GpuProgram.Compile(device, vert, LitShader.ReadResource("lit.frag"), defines, "foliage", out var log);
        Assert.True(lit != null, log);
        Assert.True(InstancedDrawer.Supports(lit)); // instance attributes where the instanced draws put them
        foreach (var name in new[] { "foliageWind", "foliageWave", "foliageBend", "foliageInteractorCount", "foliageInteractors", "foliageInteractorStrength" })
            Assert.True(lit.Find(name) >= 0, name);
        var depth = GpuProgram.Compile(device, LitShader.InjectDefines(vert, FoliagePrograms.ShadowDefine), LitShader.ReadResource("shadow_cutout.frag"), defines,
            "foliage depth cutout", out log);
        Assert.True(depth != null, log);
        Assert.True(new DepthProgram(depth).CanInstance);
    }
}
