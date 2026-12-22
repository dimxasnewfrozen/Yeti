using System.Numerics;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// The foliage programs (M22 S7): foliage.vert (wind and interaction) with lit.frag, and its depth variants with
/// shadow.frag and shadow_cutout.frag. Compiled on first use; a layer whose material has its own shader draws with that
/// instead, without wind.
/// </summary>
internal sealed class FoliagePrograms
{
    private int _state; // 0 not compiled, 1 ok, -1 failed

    public GpuProgram? Lit { get; private set; }
    public DepthProgram? Depth { get; private set; }
    public DepthProgram? Cutout { get; private set; }

    /// <summary>The vertex shader's file.</summary>
    public const string VertexFile = "foliage.vert";

    /// <summary>The <c>#define</c> of the depth variants.</summary>
    public const string ShadowDefine = "#define SHADOW_PASS 1\n";

    /// <summary>Compiles the programs once (needs the device); false if they failed.</summary>
    public bool Ensure(Lighting lighting, Action<string>? warning)
    {
        if (_state != 0) return _state > 0;
        if (!GpuInterop.HasDevice) return false;
        _state = -1;
        var defines = lighting.FreezeDefines();
        var vert = LitShader.ReadResource(VertexFile);
        var depthVert = LitShader.InjectDefines(vert, ShadowDefine);
        var lit = GpuProgram.Compile(vert, LitShader.ReadResource("lit.frag"), defines, "foliage", out var a);
        var depth = GpuProgram.Compile(depthVert, LitShader.ReadResource("shadow.frag"), defines, "foliage depth", out var b);
        var cutout = GpuProgram.Compile(depthVert, LitShader.ReadResource("shadow_cutout.frag"), defines, "foliage depth cutout", out var c);
        if (lit == null || depth == null || cutout == null)
        {
            warning?.Invoke("The foliage shaders failed to compile; foliage draws without wind. " + a + b + c);
            lit?.Release();
            depth?.Release();
            cutout?.Release();
            return false;
        }
        // M23b B5a: on the native device's full tier the three programs draw through their v2 twins (LitInterface2.Foliage:
        // the mesh record plus the wind). Their lit twin has no ray-traced variant, so foliage keeps its shadow maps and
        // image-based ambient there, as on v1.
        if (LitInterface2.AttachTwin(lit, V2ProgramKind.Lit, false, VertexFile, "lit.frag", defines, "foliage (v2)", null, LitInterface2.Foliage))
            lit.V2!.Source = null;
        LitInterface2.AttachTwin(depth, V2ProgramKind.Depth, false, VertexFile, "shadow.frag", defines, "foliage depth (v2)", null, LitInterface2.Foliage,
            ShadowDefine);
        LitInterface2.AttachTwin(cutout, V2ProgramKind.Depth, false, VertexFile, "shadow_cutout.frag", defines, "foliage depth cutout (v2)", null,
            LitInterface2.Foliage, ShadowDefine);
        Lit = lit;
        Depth = new DepthProgram(depth);
        Cutout = new DepthProgram(cutout);
        _state = 1;
        return true;
    }

    /// <summary>The lit program with this pass's view uniforms (through <paramref name="lit"/>).</summary>
    public LitProgram? UseLit(LitShader lit) => Lit is { } p ? lit.Use(p) : null;

    /// <summary>
    /// Pushes the wind, the interactors and one prototype's bend to <paramref name="program"/> (a foliage program), or with
    /// <paramref name="stage"/> (M23b B5a: a v2 twin draws it) only keeps them in its block for the twin's draw record.
    /// </summary>
    /// <remarks>
    /// M24 A1: <paramref name="blade"/> is foliage.vert's <c>foliageBlade</c>: the blade width (m), the fewest pixels (0:
    /// no widening), the camera's pixels per meter at 1 m (<see cref="MeshDraw.PixelScale"/>) and the root occlusion.
    /// </remarks>
    public static void SetWind(GpuProgram program, in FoliageFrame frame, FoliageInteraction interaction, float response, float bendHeight, Vector4 blade,
        bool stage = false)
    {
        var w = program.Begin();
        w.Set(program.Find("foliageWind"), frame.Wind);
        w.Set(program.Find("foliageWave"), frame.Wave);
        w.Set(program.Find("foliageWindStep"), frame.Step); // M22 S4 (SDL3 programs only)
        w.Set(program.Find("foliageBend"), new Vector4(response, MathF.Max(bendHeight, 0.01f), frame.GustNumber, frame.MaxBend));
        w.Set(program.Find("foliageBlade"), blade);
        var count = interaction.Count;
        w.Set(program.Find("foliageInteractorCount"), count);
        if (count > 0)
        {
            w.SetArray(program.Find("foliageInteractors"), interaction.Circles.AsSpan(0, count));
            Span<Vector4> strengths = stackalloc Vector4[FoliageSettings.MaxInteractors / 4];
            for (var i = 0; i < count; i++) strengths[i >> 2] = Set(strengths[i >> 2], i & 3, interaction.Strengths[i]);
            w.SetArray(program.Find("foliageInteractorStrength"), strengths[..((count + 3) / 4)]);
        }
        if (stage) program.Stage(w);
        else program.Push(w);

        static Vector4 Set(Vector4 v, int i, float value)
        {
            v[i] = value;
            return v;
        }
    }

    public void Unload()
    {
        Lit?.Release();
        Depth?.Program.Release();
        Cutout?.Program.Release();
        Lit = null;
        Depth = Cutout = null;
        _state = 0;
    }
}

/// <summary>The frame's wind uniforms (M22 S7).</summary>
internal struct FoliageFrame
{
    public Vector4 Wind, Wave;
    public float GustNumber, MaxBend;

    /// <summary>M22 S4: seconds since last frame's wind (its motion vectors); 0 on the first frame or after a jump in time.</summary>
    public float Step;
}

/// <summary>
/// Gathers and draws <see cref="FoliageLayer"/>s (M22 S7, D-076): resolves each layer's rules and prototypes once per
/// frame; GPU layers (<see cref="GpuFoliage"/>) are culled per camera in compute and drawn indirect, CPU layers keep
/// placed tiles around the cameras and are culled per instance. Both draw through the foliage programs, in the lit
/// pass and (casting layers) every shadow pass.
/// </summary>
internal sealed class FoliageKind3D : RenderableKind3D<FoliageKind3D.Item>
{
    internal struct Item
    {
        public FoliageLayerState Layer;
    }

    private readonly FoliageSettings _settings;
    private App _app = null!;
    private AssetServer _assets = null!;
    private Meshes _meshes = null!;
    private Models _models = null!;
    private Textures _textures = null!;
    private float _pixels, _near; // the camera's pixels per unit a unit away, and its near plane (texture streaming)
    private Lods _lods = null!;
    private Lighting _lighting = null!;
    private ImpostorRenderer _impostors = null!;
    private LitShader _shader = null!;
    private RenderPipeline _pipeline = null!;
    private Time _time = null!;
    private Query<FoliageLayer> _layersQuery = null!;
    private Query<RenderMatrix, FoliageInteractor> _interactors = null!;
    private Query<RenderMatrix, FoliageExclusion> _exclusionsQuery = null!;
    private readonly Dictionary<int, FoliageLayerState> _states = [];
    private readonly List<FoliageLayerState> _active = [];
    private readonly List<int> _gone = [];
    private readonly FoliageInteraction _interaction = new();
    private Vector4[] _exclusions = new Vector4[16];
    private uint[] _exclusionMasks = new uint[16];
    private int _exclusionCount;
    private readonly FoliagePrograms _programs = new();
    private readonly LodBatches _batches = new();
    private readonly Stack<FoliageTile> _pool = new();
    private readonly List<(int X, int Z)> _evict = [];
    private (float Distance, int X, int Z)[] _missing = new (float, int, int)[256];
    private FoliageFrame _frame;
    private float _lastWindTime = float.NaN;
    private bool _gpuPrepared, _warnedGl;
    private int _cpuInstances;

    // The current camera (BeginView).
    private int _camera;
    private Vector3 _eye;
    private float _projScale = 1f, _lodBias = 1f;
    private bool _orthographic;

    public FoliageKind3D(FoliageSettings settings) => _settings = settings;

    /// <summary>The GPU path (null without one: every layer on the CPU).</summary>
    public GpuFoliage? Gpu { get; set; }

    /// <summary>The quality caps (density, distance, GPU budget).</summary>
    public RenderQuality? Quality { get; set; }

    /// <summary>Where problems are reported (a forced GPU layer on GL, shaders that don't compile).</summary>
    public Action<string>? Warning { get; set; }

    /// <summary>The layers this frame (tests).</summary>
    internal IReadOnlyList<FoliageLayerState> Layers => _active;

    /// <summary>The interactors this frame (tests).</summary>
    internal FoliageInteraction Interaction => _interaction;

    /// <summary>The programs (tests).</summary>
    internal FoliagePrograms Programs => _programs;

    /// <summary>Whether a GPU layer wants the camera's depth as a texture (Hi-Z).</summary>
    public bool WantsDepth
    {
        get
        {
            if (!_settings.HiZCulling || !_settings.WindowCamerasUsePostBuffer) return false;
            foreach (var l in _active)
                if (l.OnGpu) return true;
            return false;
        }
    }

    public override void Attach(App app, LitShader shader)
    {
        _app = app;
        _assets = app.Resources.Get<AssetServer>();
        _meshes = app.Resources.Get<Meshes>();
        _models = app.Resources.Get<Models>();
        _textures = app.Resources.Get<Textures>();
        _lods = app.Resources.Get<Lods>();
        _lighting = app.Resources.Get<Lighting>();
        _impostors = app.Resources.Get<Impostors>().Renderer!;
        _pipeline = app.Resources.Get<RenderPipeline>();
        _time = app.Time;
        _shader = shader;
        _layersQuery = app.World.Query<FoliageLayer>();
        _interactors = app.World.Query<RenderMatrix, FoliageInteractor>();
        _exclusionsQuery = app.World.Query<RenderMatrix, FoliageExclusion>();
    }

    // ---------------------------------------------------------------- per frame

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        _active.Clear();
        _gpuPrepared = false;
        var lastPasses = Gpu?.ComputePasses ?? 0; // the last frame's cameras culled after its Gather
        var frame = _time.Frame;
        _impostors.BeginFrame(frame);
        _cpuInstances = 0;
        GatherInteractors();
        GatherExclusions();
        _app.Resources.TryGet<TerrainQueries>(out var terrains);
        foreach (var chunk in _layersQuery.Chunks)
        {
            var layers = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < layers.Length; i++)
            {
                var entity = entities[i];
                if (!_states.TryGetValue(entity.Id, out var state))
                {
                    state = new FoliageLayerState { Entity = entity.Id };
                    _states[entity.Id] = state;
                }
                state.Seen = frame;
                state.Layer = layers[i];
                if (terrains == null || !Resolve(state, entity, terrains)) continue;
                _active.Add(state);
                var payload = AddPayload(new Item { Layer = state });
                queue.Add(Id, payload, state.Layer.Layer, (ulong)payload, false, state.Center, state.Radius, state.CastsShadows);
            }
        }
        foreach (var (id, state) in _states)
            if (state.Seen != frame) _gone.Add(id);
        foreach (var id in _gone)
        {
            var state = _states[id];
            Gpu?.Release(state);
            foreach (var tile in state.Tiles.Values) _pool.Push(tile);
            _states.Remove(id);
        }
        _gone.Clear();
        EvictTiles(frame);

        var wind = FoliageWind.Uniforms(_settings, (float)(_time.Elapsed % 100_000.0));
        var step = wind.Wind.W - _lastWindTime;
        _lastWindTime = wind.Wind.W;
        _frame = new FoliageFrame
        {
            Wind = wind.Wind, Wave = wind.Wave, GustNumber = wind.GustNumber, MaxBend = MathF.Max(_settings.MaxBend, 0f),
            Step = step > 0f && step < 0.25f ? step : 0f,
        };
        _programs.Ensure(_lighting, Warning);

        var anyGpu = false;
        foreach (var l in _active) anyGpu |= l.OnGpu;
        if (anyGpu && Gpu != null && GpuInterop.Commands(Gpu.DeviceSource()) is { } cmd)
            _gpuPrepared = Gpu.Prepare(cmd, _active, _impostors.QuadGpu, _meshes, _models);
        if (anyGpu && !_gpuPrepared)
            foreach (var l in _active) l.OnGpu = false; // this frame on the CPU

        var gpuLayers = 0;
        foreach (var l in _active)
            if (l.OnGpu) gpuLayers++;
        _settings.LastFrame = new FoliageStats(Gpu?.Available ?? false, gpuLayers, _active.Count - gpuLayers, Gpu?.Candidates ?? 0, _gpuPrepared ? Gpu!.Capacity : 0,
            _settings.LastFrame.CpuInstances, CountTiles(), lastPasses);
    }

    private int CountTiles()
    {
        var n = 0;
        foreach (var s in _states.Values) n += s.Tiles.Count;
        return n;
    }

    private void GatherInteractors()
    {
        var recovery = _settings.InteractionRecovery;
        _interaction.Begin((float)_time.Delta, recovery);
        foreach (var chunk in _interactors.Chunks)
        {
            var ms = chunk.Span1;
            var fs = chunk.Span2;
            var ids = chunk.Entities;
            for (var i = 0; i < ms.Length; i++) _interaction.Add(ids[i].Id, ms[i].Value.Translation, fs[i].Radius, fs[i].Strength, recovery);
        }
        _interaction.End(recovery);
    }

    private void GatherExclusions()
    {
        _exclusionCount = 0;
        foreach (var chunk in _exclusionsQuery.Chunks)
        {
            var ms = chunk.Span1;
            var es = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
            {
                if (!(es[i].Radius > 0f)) continue;
                if (_exclusionCount == _exclusions.Length)
                {
                    Array.Resize(ref _exclusions, _exclusionCount * 2);
                    Array.Resize(ref _exclusionMasks, _exclusionCount * 2);
                }
                _exclusions[_exclusionCount] = new Vector4(ms[i].Value.Translation, es[i].Radius);
                _exclusionMasks[_exclusionCount++] = es[i].Mask;
            }
        }
    }

    /// <summary>Resolves a layer for this frame: its terrain, rules, prototypes, ring and where it runs. False when it can't draw.</summary>
    private bool Resolve(FoliageLayerState state, Entity entity, TerrainQueries terrains)
    {
        ref readonly var layer = ref state.Layer;
        var protos = layer.Prototypes;
        if (protos == null || protos.Length == 0) return false;
        var ground = entity.Has<Terrain>() ? entity : entity.Parent;
        if (!ground.IsAlive || !ground.Has<Terrain>() || !terrains.TryGetData(ground, out var data)) return false;
        state.Terrain = data;
        var distanceScale = Scale(Quality?.FoliageDistance) * _settings.DistanceScale;
        var densityScale = Scale(Quality?.FoliageDensity) * _settings.Density;
        var rules = state.Rules;
        rules.Terrain = data;
        rules.Origin = Terrain.GetOrigin(ground);
        rules.Seed = layer.Seed;
        rules.TileSize = layer.TileSize > 0f && float.IsFinite(layer.TileSize) ? Math.Clamp(layer.TileSize, 0.5f, 256f) : 8f;
        rules.SplatLayer = layer.TerrainLayer >= 0 && layer.TerrainLayer < TerrainData.MaxLayers ? layer.TerrainLayer : -1;
        rules.Map = layer.DensityMap;
        rules.Set(layer.Rules, densityScale);
        if (!rules.SetWeights(protos)) return false;
        state.Density = MathF.Max(0f, layer.Rules.Density) * densityScale;

        // Prototypes.
        state.ProtoCount = rules.Prototypes;
        state.CastsShadows = false;
        var reach = 0f;
        var allLimited = true;
        var farthest = 0f;
        for (var p = 0; p < state.ProtoCount; p++)
        {
            var fp = state.Protos[p];
            fp.Source = protos[p];
            fp.Valid = false;
            fp.Atlas = null;
            fp.Share = p == 0 ? rules.Pick[0] : rules.Pick[p] - rules.Pick[p - 1];
            ref readonly var proto = ref fp.Source.Prototype;
            var level0 = proto.Lod.Level0;
            BoundingSphere sphere;
            if (level0.Model.IsValid)
            {
                if (!_models.TryGet(level0.Model.Id, out var asset)) continue;
                sphere = asset.Bounds;
            }
            else if (!_meshes.TryGet(level0.Mesh.Id, out _, out sphere)) continue;
            fp.Valid = true;
            var draw = proto.DrawDistance > 0f ? proto.DrawDistance * distanceScale : float.PositiveInfinity;
            if (proto.DrawDistance > 0f) farthest = MathF.Max(farthest, draw);
            else allLimited = false;
            fp.Bounds = new ScatterBounds
            {
                Valid = true, Center = sphere.Center, Radius = sphere.Radius, DrawDistance = draw, DrawDistanceSquared = draw * draw,
                FadeStart = ScatterFade.Start(proto.DrawDistance * distanceScale, proto.FadeDistance * distanceScale), CastShadows = proto.CastShadows,
                ShadowDistance = ScatterBounds.ShadowReach(proto.ShadowDistance * distanceScale, draw),
            };
            fp.Bounds.ShadowDistanceSquared = fp.Bounds.ShadowDistance * fp.Bounds.ShadowDistance;
            fp.Casts = layer.CastShadows && proto.CastShadows;
            state.CastsShadows |= fp.Casts;
            fp.MeshLevels = proto.Lod.LevelCount;
            if (proto.Lod.Impostor && _lods.ImpostorsEnabled)
                fp.Atlas = level0.Model.IsValid ? _impostors.Request(ImpostorSource.Of(level0.Model))
                    : _impostors.Request(ImpostorSource.Of(level0.Mesh, proto.Material));
            Array.Clear(fp.Thresholds);
            fp.SlotCount = LodMath.Thresholds(proto.Lod, fp.MeshLevels, fp.Atlas != null, fp.Thresholds);
            fp.Response = fp.Source.Stiffness > 0f ? 1f / fp.Source.Stiffness : 0f;
            fp.BendHeight = fp.Source.BendHeight > 0f ? fp.Source.BendHeight : MathF.Max(sphere.Center.Y + sphere.Radius, 0.05f);
            reach = MathF.Max(reach, sphere.Center.Length() + sphere.Radius);
        }
        var ring = layer.Distance > 0f ? layer.Distance * distanceScale : allLimited && farthest > 0f ? farthest : _settings.DefaultDistance * distanceScale;
        state.Ring = MathF.Min(ring, 100_000f);

        // The queue item covers the terrain (the ring follows each camera).
        var size = data.Size;
        state.Center = rules.Origin + new Vector3(size.X * 0.5f, data.HeightScale * 0.5f, size.Y * 0.5f);
        state.Radius = new Vector3(size.X * 0.5f, data.HeightScale * 0.5f, size.Y * 0.5f).Length() + reach * MathF.Max(rules.ScaleMax, 1f);

        // Exclusions for this layer.
        state.ExclusionCount = 0;
        var bit = 1u << Math.Clamp(layer.ExclusionGroup, 0, 31);
        for (var i = 0; i < _exclusionCount && state.ExclusionCount < FoliageSettings.MaxExclusions; i++)
            if ((_exclusionMasks[i] & bit) != 0) state.Exclusions[state.ExclusionCount++] = _exclusions[i];

        // Where it runs.
        state.OnGpu = Decide(layer.Placement, Gpu, ref _warnedGl, Warning);

        // The CPU tiles stay valid while the rules and the ground do.
        var signature = Signature(state);
        if (signature != state.Signature)
        {
            foreach (var tile in state.Tiles.Values) _pool.Push(tile);
            state.Tiles.Clear();
            state.Signature = signature;
        }
        return true;
    }

    /// <summary>
    /// Whether a layer with <paramref name="placement"/> runs on <paramref name="gpu"/>: Auto and Gpu when it is
    /// available. A forced one that can't logs one warning (the first time, through <paramref name="warned"/>).
    /// </summary>
    internal static bool Decide(FoliagePlacement placement, GpuFoliage? gpu, ref bool warned, Action<string>? warning)
    {
        var available = gpu is { Available: true };
        if (placement == FoliagePlacement.Gpu && !available && !warned)
        {
            warned = true;
            warning?.Invoke(gpu != null && gpu.HasCompute
                ? "GPU foliage is unavailable (no GPU instance budget at this quality tier, or the kernels failed to compile): layers with Placement = Gpu place on the CPU."
                : "This GPU backend has no compute shaders (raylib/OpenGL 3.3): foliage layers with Placement = Gpu place on the CPU.");
        }
        return placement != FoliagePlacement.Cpu && available;
    }

    private static float Scale(float? value) => value is { } v && v >= 0f && float.IsFinite(v) ? v : 1f;

    private static int Signature(FoliageLayerState state)
    {
        var r = state.Rules;
        var h = new HashCode();
        h.Add(r.Terrain);
        h.Add(r.Terrain.HeightRevision);
        h.Add(r.Terrain.SplatRevision);
        h.Add(r.Origin);
        h.Add(r.SplatLayer);
        h.Add(r.Map);
        h.Add(r.Map?.Revision ?? 0);
        h.Add(r.Seed);
        h.Add(r.TileSize);
        h.Add(r.Cells);
        h.Add(r.Acceptance);
        h.Add(r.HeightMin);
        h.Add(r.HeightMax);
        h.Add(r.CosMin);
        h.Add(r.CosMax);
        h.Add(r.YawRange);
        h.Add(r.ScaleMin);
        h.Add(r.ScaleMax);
        h.Add(r.Align);
        h.Add(r.Offset);
        for (var i = 0; i < r.Prototypes; i++) h.Add(r.Pick[i]);
        return h.ToHashCode();
    }

    private void EvictTiles(long frame)
    {
        foreach (var state in _states.Values)
        {
            foreach (var (key, tile) in state.Tiles)
                if (tile.Used < frame - 120) _evict.Add(key);
            foreach (var key in _evict)
            {
                _pool.Push(state.Tiles[key]);
                state.Tiles.Remove(key);
            }
            _evict.Clear();
        }
    }

    // ---------------------------------------------------------------- per camera

    public override void PrepareView(in CameraView view)
    {
        Begin(view);
        if (_gpuPrepared && Gpu != null && GpuInterop.Commands(Gpu.DeviceSource()) is { } cmd)
        {
            var v = new GpuFoliage.View
            {
                Camera = view.Entity.Id, Eye = view.Position, ViewProjection = view.CullingViewProjection, ProjScale = _projScale, Orthographic = _orthographic,
                LodEnabled = _lods.Enabled, ForceLevel = _lods.Enabled ? _lods.ForceLevel : -1, LodBias = _lodBias,
            };
            Gpu.Cull(cmd, v);
        }
        PlaceTiles();
    }

    public override void BeginView(in CameraView view) => Begin(view);

    /// <inheritdoc />
    /// <remarks>
    /// The GPU places the instances, so the nearest one is taken to stand on the ground under the camera: the bounds below
    /// keep it no farther than half the camera's height over it (slopes), less the plant's own reach. Every mesh level is
    /// reported that near.
    /// </remarks>
    public override void ReportTextures(int payload, TextureStreaming streaming, float pixelsPerUnit)
    {
        var state = Payloads[payload].Layer;
        var ground = state.Terrain is { } terrain ? state.Rules.Origin.Y + terrain.SampleHeight(_eye.X - state.Rules.Origin.X, _eye.Z - state.Rules.Origin.Z) : _eye.Y;
        for (var p = 0; p < state.ProtoCount; p++)
        {
            var proto = state.Protos[p];
            if (!proto.Valid) continue;
            ref readonly var prototype = ref proto.Source.Prototype;
            if (pixelsPerUnit <= 0f)
            {
                LodDraw.Claim(streaming, prototype, _models);
                continue;
            }
            var scale = MathF.Max(state.Rules.ScaleMax, 1e-3f);
            var distance = (_eye.Y - ground) * 0.5f - (proto.Bounds.Center.Length() + proto.Bounds.Radius) * scale;
            var pixels = MathF.Max(pixelsPerUnit, _orthographic ? _pixels : _pixels / MathF.Max(distance, _near)) * scale;
            for (var slot = 0; slot < proto.MeshLevels; slot++)
            {
                var level = prototype.Lod.GetLevel(slot);
                if (_models.TryGet(level.Model.Id, out var asset)) streaming.ReportModel(asset, slot, pixels);
                else if (_meshes.TryGet(level.Mesh.Id, out var mesh, out var bounds)) streaming.ReportMaterial(prototype.Material, mesh, bounds.Radius, pixels);
            }
        }
    }

    private void Begin(in CameraView view)
    {
        _camera = view.Entity.Id;
        _eye = view.Position;
        var p = view.Projection;
        _orthographic = p.M44 != 0f;
        _pixels = p.M22 * view.ViewportHeight * 0.5f;
        _near = MathF.Max(view.Near, 1e-3f);
        _projScale = MathF.Abs(p.M22) > 0 ? MathF.Abs(p.M22) : 1f;
        _lodBias = (_lods.Bias > 0 ? _lods.Bias : 1f) * (Quality?.LodScale ?? 1f);
    }

    /// <summary>Places the CPU layers' missing tiles around the current camera, nearest first, within the per-frame budget.</summary>
    private void PlaceTiles()
    {
        var frame = _time.Frame;
        var budget = _settings.CpuTilesPerFrame > 0 ? _settings.CpuTilesPerFrame : int.MaxValue;
        foreach (var state in _active)
        {
            if (state.OnGpu) continue;
            var rules = state.Rules;
            var (gx, gz, cx, cz) = FoliageMath.Grid(_eye, state.Ring, rules.TileSize);
            if ((long)cx * cz > 65536) continue;
            var missing = 0;
            for (var z = gz; z < gz + cz; z++)
                for (var x = gx; x < gx + cx; x++)
                {
                    if (!FoliageMath.TileInRing(x, z, rules.TileSize, _eye, state.Ring)) continue;
                    if (state.Tiles.TryGetValue((x, z), out var tile))
                    {
                        tile.Used = frame;
                        continue;
                    }
                    if (missing == _missing.Length) Array.Resize(ref _missing, missing * 2);
                    var mx = (x + 0.5f) * rules.TileSize - _eye.X;
                    var mz = (z + 0.5f) * rules.TileSize - _eye.Z;
                    _missing[missing++] = (mx * mx + mz * mz, x, z);
                }
            if (missing == 0) continue;
            _missing.AsSpan(0, missing).Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
            for (var i = 0; i < missing && budget > 0; i++, budget--)
            {
                var (_, x, z) = _missing[i];
                var tile = _pool.Count > 0 ? _pool.Pop() : new FoliageTile();
                Fill(tile, rules, x, z);
                tile.Used = frame;
                state.Tiles[(x, z)] = tile;
            }
        }
    }

    /// <summary>Places tile (<paramref name="x"/>, <paramref name="z"/>) by <paramref name="rules"/> (<see cref="FoliageMath.Place"/>).</summary>
    internal static void Fill(FoliageTile tile, FoliagePlacementRules rules, int x, int z)
    {
        tile.X = x;
        tile.Z = z;
        tile.Count = 0;
        var cells = rules.Cells * rules.Cells;
        for (var c = 0; c < cells; c++)
            if (FoliageMath.Place(rules, x, z, c, out var world, out var prototype)) tile.Add(world, prototype);
    }

    // ---------------------------------------------------------------- ray tracing (M23b B1)

    /// <inheritdoc />
    /// <remarks>
    /// Sparse layers only (<see cref="RayTracing.FoliageMaxDensity"/>: trees, not grass): the whole layer is placed on the
    /// CPU by the same rules as the GPU (<see cref="FoliageMath.Place"/>, the exclusions applied, no ring), once while its
    /// rules hold, and its instances join the scene at level <see cref="RayTracing.LodLevel"/>, at rest (no wind).
    /// </remarks>
    public override void CollectRayTracing(int payload, RayTracingScene scene)
    {
        var state = Payload(payload).Layer;
        if (state.Terrain == null || !(state.Density > 0f) || state.Density > scene.Settings.FoliageMaxDensity) return;
        if (state.RaySignature != state.Signature) PlaceAll(state);
        for (var i = 0; i < state.RayCount; i++)
        {
            var fp = state.Protos[state.RayPrototypes[i]];
            if (!fp.Valid) continue;
            ref readonly var prototype = ref fp.Prototype;
            var slot = Math.Min(scene.Settings.LodLevel, Math.Max(1, fp.MeshLevels) - 1);
            var level = prototype.Lod.GetLevel(slot);
            ref readonly var world = ref state.RayWorlds[i];
            if (level.Model.IsValid)
            {
                if (_models.TryGet(level.Model.Id, out var asset))
                    scene.AddModel(asset, slot, asset.Transform * world, Color.White, prototype.Material.AlphaCutoff, prototype.Material.TwoSided, false, Id);
            }
            else if (level.Mesh.IsValid && _meshes.TryGet(level.Mesh.Id, out var mesh, out _))
                scene.Add(mesh, world, RayTracingScene.SurfaceOf(prototype.Material, _textures), Id);
        }
    }

    /// <summary>Places every tile over the layer's terrain for the ray-tracing scene (<see cref="FoliageLayerState.RayWorlds"/>).</summary>
    internal static void PlaceAll(FoliageLayerState state)
    {
        state.RayCount = 0;
        state.RaySignature = state.Signature;
        var rules = state.Rules;
        var data = rules.Terrain;
        if (data == null) return;
        var tile = rules.TileSize;
        int x0 = (int)MathF.Floor(rules.Origin.X / tile), z0 = (int)MathF.Floor(rules.Origin.Z / tile);
        int x1 = (int)MathF.Ceiling((rules.Origin.X + data.Size.X) / tile), z1 = (int)MathF.Ceiling((rules.Origin.Z + data.Size.Y) / tile);
        var cells = rules.Cells * rules.Cells;
        var exclusions = state.ExclusionSpan;
        for (var z = z0; z < z1; z++)
            for (var x = x0; x < x1; x++)
                for (var c = 0; c < cells; c++)
                {
                    if (!FoliageMath.Place(rules, x, z, c, out var world, out var prototype)) continue;
                    if (exclusions.Length > 0 && FoliageMath.Excluded(exclusions, new Vector2(world.M41, world.M43))) continue;
                    if (state.RayCount == state.RayWorlds.Length)
                    {
                        Array.Resize(ref state.RayWorlds, Math.Max(64, state.RayCount * 2));
                        Array.Resize(ref state.RayPrototypes, state.RayWorlds.Length);
                    }
                    state.RayWorlds[state.RayCount] = world;
                    state.RayPrototypes[state.RayCount++] = (byte)prototype;
                }
    }

    // ---------------------------------------------------------------- drawing

    public override void Draw(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, false);

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, true);

    private void DrawRun(ReadOnlySpan<RenderItem3D> run, bool depth)
    {
        _batches.Reset();
        var gpuDrew = false;
        foreach (ref readonly var item in run)
        {
            var state = Payload(item.Payload).Layer;
            if (state.OnGpu)
            {
                if (Gpu == null || Gpu.CulledCamera != _camera) continue; // not culled for this view (a probe bake)
                DrawGpu(state, depth);
                gpuDrew = true;
            }
            else CullCpu(state, depth, _active.IndexOf(state));
        }
        for (var b = 0; b < _batches.Count; b++)
        {
            var batch = _batches[b];
            var proto = _active[batch.Owner >> 16].Protos[batch.Owner & 0xFFFF];
            DrawSlot(proto, batch.Type == LodBatchType.Impostor ? proto.MeshLevels : batch.Level, depth, batch.Instances, default, gpu: false, batch.Atlas);
            if (!depth) _cpuInstances += batch.Count;
        }
        if (!depth)
            _settings.LastFrame = _settings.LastFrame with { CpuInstances = _cpuInstances };
        if (gpuDrew && !depth && Gpu!.DeviceSource() is { } device) Gpu.CaptureDepth(device, _shader.MeshDraw, _camera);
    }

    private void DrawGpu(FoliageLayerState state, bool depth)
    {
        var gpu = Gpu!;
        for (var p = 0; p < state.ProtoCount; p++)
        {
            var proto = state.Protos[p];
            if (!proto.Valid) continue;
            var first = depth ? proto.ShadowSlot : proto.CameraSlot;
            if (first < 0) continue;
            for (var s = 0; s < proto.SlotCount; s++)
                DrawSlot(proto, s, depth, default, gpu.Source(first + s), gpu: true, proto.Atlas);
        }
    }

    /// <summary>Culls a CPU layer's tiles for the current camera (or shadow tile) into the batches.</summary>
    private void CullCpu(FoliageLayerState state, bool depth, int index)
    {
        if (index < 0) return;
        ref readonly var frustum = ref _pipeline.Pass.Frustum;
        var ring = state.Ring;
        var ring2 = ring * ring;
        var tileSize = state.Rules.TileSize;
        var exclusions = state.ExclusionSpan;
        var lodOn = _lods.Enabled;
        var force = _lods.Enabled ? _lods.ForceLevel : -1;
        Span<float> thresholds = stackalloc float[LodMath.MaxSlots];
        foreach (var tile in state.Tiles.Values)
        {
            if (!FoliageMath.TileInRing(tile.X, tile.Z, tileSize, _eye, ring)) continue;
            for (var i = 0; i < tile.Count; i++)
            {
                var p = tile.Prototypes[i];
                if (p >= state.ProtoCount) continue;
                var proto = state.Protos[p];
                if (!proto.Valid || (depth && !proto.Casts)) continue;
                ref readonly var world = ref tile.Worlds[i];
                float dx = world.M41 - _eye.X, dz = world.M43 - _eye.Z;
                if (dx * dx + dz * dz > ring2) continue;
                if (exclusions.Length > 0 && FoliageMath.Excluded(exclusions, new Vector2(world.M41, world.M43))) continue;
                ref readonly var bounds = ref proto.Bounds;
                var center = Vector3.Transform(bounds.Center, world);
                var radius = bounds.Radius * tile.Scales[i];
                var distance = Vector3.Distance(center, _eye);
                if (distance > bounds.DrawDistance || (depth && !bounds.CastsAt(distance))) continue;
                if (!frustum.Intersects(center, radius)) continue;
                proto.Thresholds.AsSpan(0, proto.SlotCount).CopyTo(thresholds);
                var choice = Choose(proto, thresholds[..proto.SlotCount], radius, distance, lodOn, force);
                var owner = (index << 16) | p;
                if (depth)
                {
                    var slot = choice.Fade > 0.5f ? choice.Next : choice.Slot;
                    if (slot < 0) continue;
                    slot = LodMath.ShadowSlot(slot, proto.MeshLevels, proto.Prototype.Lod.Shadows);
                    if (slot >= proto.SlotCount || (slot == proto.MeshLevels && proto.Prototype.Lod.ImpostorShadows == ImpostorShadows.None)) continue;
                    AddSlot(owner, proto, slot, world, 127);
                    continue;
                }
                if (choice.Slot >= proto.SlotCount) continue;
                byte fade = 0;
                if (bounds.FadeStart < bounds.DrawDistance) fade = ScatterFade.ForDistance(bounds, distance);
                AddSlot(owner, proto, choice.Slot, world, LodMath.WithOccluderFade(choice.PrimaryCode, fade));
                if (choice.Fade > 0 && choice.Next >= 0 && choice.Next < proto.SlotCount)
                    AddSlot(owner, proto, choice.Next, world, LodMath.WithOccluderFade(choice.NextCode, fade));
            }
        }
    }

    /// <summary>
    /// The level of an instance, as foliage_place.comp picks it: forced, or off (level 0), or by the metric with the
    /// crossfade band. No hysteresis (instances aren't kept from frame to frame on the GPU).
    /// </summary>
    internal LodChoice Choose(FoliageProto proto, ReadOnlySpan<float> thresholds, float radius, float distance, bool lodOn, int force)
    {
        if (force >= 0) return new LodChoice { Slot = Math.Min(force, thresholds.Length - 1), Next = -1 };
        if (!lodOn) return new LodChoice { Slot = 0, Next = -1 };
        var lod = proto.Prototype.Lod;
        var s = LodMath.Measure(lod.Metric, radius, distance, _projScale, _orthographic, _lodBias);
        return LodChoice.Choose(s, thresholds, -1, 0f, lod.FadeBand, -1);
    }

    private void AddSlot(int owner, FoliageProto proto, int slot, in Matrix4x4 world, byte code)
    {
        ref readonly var prototype = ref proto.Prototype;
        var color = LodDraw.WithCode(prototype.Material.Albedo, code);
        if (slot < proto.MeshLevels)
        {
            var level = prototype.Lod.GetLevel(slot);
            if (level.Model.IsValid)
            {
                if (_models.TryGet(level.Model.Id, out var asset))
                    _batches.Add(owner, LodBatchType.Model, level.Model.Id, slot, null, asset.Transform * world, color);
            }
            else if (level.Mesh.IsValid) _batches.Add(owner, LodBatchType.Mesh, level.Mesh.Id, slot, null, world, color);
            return;
        }
        if (slot == proto.MeshLevels && proto.Atlas != null) _batches.Add(owner, LodBatchType.Impostor, proto.Atlas.Id, 0, proto.Atlas, world, color);
    }

    /// <summary>Sets a foliage program's wind for <paramref name="proto"/> (staged for its v2 twin when the camera draws v2 programs, M23b B5a).</summary>
    private void SetWind(GpuProgram program, FoliageProto proto)
    {
        var draws = _shader.MeshDraw;
        var v2 = program.V2 != null && draws.DrawsV2;
        // M24 A1: blades widen only where the dither is averaged (a v2 camera with temporal anti-aliasing, MeshDraw.CoverageMode).
        var minPixels = v2 && draws.CoverageMode == MeshDraw.CoverageDither ? _settings.MinBladePixels : 0f;
        var source = proto.Source;
        var blade = new Vector4(float.IsFinite(source.BladeWidth) ? MathF.Max(source.BladeWidth, 0f) : 0f, minPixels, draws.PixelScale,
            float.IsFinite(source.RootOcclusion) ? Math.Clamp(source.RootOcclusion, 0f, 1f) : 0f);
        FoliagePrograms.SetWind(program, _frame, _interaction, proto.Response, proto.BendHeight, blade, v2);
    }

    /// <summary>Draws one slot of a prototype: a mesh level, a model level or the impostor, from CPU instances or a GPU list.</summary>
    private void DrawSlot(FoliageProto proto, int slot, bool depth, ReadOnlySpan<InstanceData> items, in IndirectInstances indirect, bool gpu, ImpostorAtlas? atlas)
    {
        // M24 A3: the prototype's branch bend and leaf flutter in the world wind (its trunk is the foliage bend).
        var wind = proto.Source.Wind;
        wind.Trunk = 0f;
        var windy = slot < proto.MeshLevels && _shader.MeshDraw.BeginWind(wind, proto.BendHeight);
        DrawSlotLevel(proto, slot, depth, items, indirect, gpu, atlas);
        if (windy) _shader.MeshDraw.WindResponse = Vector4.Zero;
    }

    private void DrawSlotLevel(FoliageProto proto, int slot, bool depth, ReadOnlySpan<InstanceData> items, in IndirectInstances indirect, bool gpu, ImpostorAtlas? atlas)
    {
        if (!gpu && items.IsEmpty) return;
        ref readonly var prototype = ref proto.Prototype;
        if (slot < proto.MeshLevels)
        {
            var level = prototype.Lod.GetLevel(slot);
            if (level.Model.IsValid)
            {
                if (_models.TryGet(level.Model.Id, out var asset)) DrawModel(proto, asset, slot, depth, items, indirect, gpu);
            }
            else if (level.Mesh.IsValid && _meshes.TryGet(level.Mesh.Id, out var mesh, out _)) DrawMesh(proto, mesh, depth, items, indirect, gpu);
            return;
        }
        if (atlas == null) return;
        if (gpu) _impostors.DrawIndirect(_shader, atlas, indirect, depth, prototype.ReceiveShadows);
        else _impostors.Draw(_shader, atlas, items, depth, prototype.ReceiveShadows);
    }

    private bool OwnShader(Shader shader) => shader.IsValid && _shader.TryUse(shader, out _);

    private void DrawMesh(FoliageProto proto, MeshData mesh, bool depth, ReadOnlySpan<InstanceData> items, in IndirectInstances indirect, bool gpu)
    {
        ref readonly var material = ref proto.Prototype.Material;
        var lit = _shader;
        var texture = material.Texture.IsValid ? _textures.Resolve(material.Texture.Id) : default;
        var custom = OwnShader(material.Shader);
        GpuProgram program;
        DrawMaterial m;
        bool canInstance;
        if (depth)
        {
            if (custom || _programs.Depth == null)
            {
                var dp = lit.Depth.Resolve(material.Shader);
                m = lit.Depth.Material(dp, material.Uniforms);
                if (material.AlphaCutoff > 0) m = lit.Depth.CutoutMaterial(ref dp, material.AlphaCutoff, texture.Handle, material.Albedo.A);
                program = dp.Program;
                canInstance = dp.CanInstance;
            }
            else
            {
                var dp = material.AlphaCutoff > 0 ? _programs.Cutout! : _programs.Depth;
                m = lit.Depth.Default;
                if (material.AlphaCutoff > 0)
                {
                    dp.Program.Set(dp.AlphaCutoff, material.AlphaCutoff);
                    m.Maps[DrawMaterial.Albedo].Texture = texture.IsValid ? texture.Handle : GpuInterop.Device.White;
                    m.Maps[DrawMaterial.Albedo].Color = new Color(255, 255, 255, material.Albedo.A);
                }
                program = dp.Program;
                canInstance = dp.CanInstance;
                SetWind(program, proto);
            }
        }
        else
        {
            var lp = custom ? lit.Resolve(material.Shader) : _programs.UseLit(lit) ?? lit.Resolve(material.Shader);
            m = lit.Material(lp, material, new Color(255, 255, 255, material.Albedo.A), texture, out var pbr);
            lp.SetSurface(material.Emissive, material.Unlit, proto.Prototype.ReceiveShadows, pbr, material.AlphaCutoff, fade: lp.CanInstance);
            lit.ApplyUniforms(lp, material.Uniforms, ref m);
            program = lp.Program;
            canInstance = lp.CanInstance;
            if (!custom && _programs.Lit != null) SetWind(program, proto);
        }
        if (gpu) LodDrawIndirect.Instanced(lit, mesh, m, program, canInstance, indirect, material.TwoSided);
        else LodDraw.Instanced(lit, mesh, m, program, canInstance, items, material.TwoSided);
    }

    private void DrawModel(FoliageProto proto, ModelAsset asset, int level, bool depth, ReadOnlySpan<InstanceData> items, in IndirectInstances indirect, bool gpu)
    {
        ref readonly var prototype = ref proto.Prototype;
        ref readonly var surface = ref prototype.Material;
        var lit = _shader;
        var custom = OwnShader(surface.Shader);
        var model = asset.Native;
        var entry = 0;
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (!asset.InLod(i, level) || model.Meshes[i].Gpu == null) continue;
            var source = gpu ? indirect.Entry(entry++) : default;
            var material = ModelRendererKind.MeshMaterial(model, i);
            var index = ModelRendererKind.MaterialIndex(model, i);
            var cutoff = surface.AlphaCutoff > 0 ? surface.AlphaCutoff : asset.Cutoff(index);
            var twoSided = surface.TwoSided || asset.TwoSided(index);
            GpuProgram program;
            bool canInstance;
            if (depth)
            {
                DepthProgram dp;
                if (custom || _programs.Depth == null)
                {
                    dp = ModelRendererKind.DepthProgramFor(lit, surface.Shader, false);
                    var dm = lit.Depth.Material(dp, surface.Uniforms);
                    if (cutoff > 0)
                    {
                        ref readonly var albedo = ref material.Maps[DrawMaterial.Albedo];
                        dm = lit.Depth.CutoutMaterial(ref dp, cutoff, albedo.Texture, albedo.Color.A);
                    }
                    material = dm;
                }
                else
                {
                    dp = cutoff > 0 ? _programs.Cutout! : _programs.Depth;
                    var dm = lit.Depth.Default;
                    if (cutoff > 0)
                    {
                        dp.Program.Set(dp.AlphaCutoff, cutoff);
                        ref readonly var albedo = ref material.Maps[DrawMaterial.Albedo];
                        dm.Maps[DrawMaterial.Albedo].Texture = albedo.Texture.IsNull ? GpuInterop.Device.White : albedo.Texture;
                        dm.Maps[DrawMaterial.Albedo].Color = new Color(255, 255, 255, albedo.Color.A);
                    }
                    material = dm;
                    SetWind(dp.Program, proto);
                }
                program = dp.Program;
                canInstance = dp.CanInstance;
            }
            else
            {
                var lp = custom ? ModelRendererKind.LitProgramFor(lit, surface.Shader, false) : _programs.UseLit(lit) ?? ModelRendererKind.LitProgramFor(lit, surface.Shader, false);
                lp.SetSurface(0f, false, prototype.ReceiveShadows, PbrSurface.Of(material, ModelRendererKind.White), cutoff, fade: lp.CanInstance);
                if (!surface.Uniforms.IsEmpty) lit.ApplyUniforms(lp, surface.Uniforms, ref material);
                program = lp.Program;
                canInstance = lp.CanInstance;
                if (!custom && _programs.Lit != null) SetWind(program, proto);
            }
            if (gpu) LodDrawIndirect.Instanced(lit, model.Meshes[i], material, program, canInstance, source, twoSided);
            else LodDraw.Instanced(lit, model.Meshes[i], material, program, canInstance, items, twoSided);
        }
    }

    /// <summary>Frees the programs and the GPU path's resources.</summary>
    public void Unload()
    {
        _programs.Unload();
        if (Gpu != null)
        {
            foreach (var s in _states.Values) Gpu.Release(s);
            Gpu.Unload();
        }
    }
}
