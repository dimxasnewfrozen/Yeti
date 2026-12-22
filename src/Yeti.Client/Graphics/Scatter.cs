using System.Numerics;
using Yeti.Assets;
using Yeti.Scatter;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// One kind of thing a <see cref="ScatterRenderer"/> draws (a tree, a rock, a bush): its geometry and levels of detail,
/// material, shadows and draw distance. Instances in the <see cref="ScatterData"/> pick it by index.
/// </summary>
/// <remarks>Create it with <c>new ScatterPrototype()</c> (or <see cref="ForMesh"/>, <see cref="ForModel(Model, string)"/>) for the defaults:
/// a white material, casting and receiving shadows, no draw distance limit.</remarks>
public struct ScatterPrototype
{
    /// <summary>A name for tools (the editor's scatter brush lists prototypes by it). Optional.</summary>
    public string? Name;

    /// <summary>
    /// The geometry and its levels: <see cref="LodGroup.Level0"/> is the full-detail mesh or model (required), the other
    /// levels and the impostor are optional. With only Level0 set and its threshold 0 there is no LOD.
    /// </summary>
    public LodGroup Lod;

    /// <summary>The material of mesh levels. Its albedo also tints model levels and the impostor.</summary>
    public Material Material;

    /// <summary>Beyond this distance from the camera (meters) instances aren't drawn, at any level, nor cast shadows. 0 (the default) for no limit.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(1)]
    public float DrawDistance;

    /// <summary>
    /// The band (meters) before <see cref="DrawDistance"/> over which instances dither out instead of popping, with the
    /// same screen-door dither as the LOD crossfade and the occluder fade, which it combines with. 0 (the default)
    /// cuts off at once; ignored without a draw distance, and capped to it. Only the built-in shaders fade (custom surface
    /// shaders cut off at the draw distance). Shadows aren't faded: they stay until the draw distance.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float FadeDistance;

    /// <summary>Whether the instances cast shadows. On by default.</summary>
    public bool CastShadows;

    /// <summary>
    /// Beyond this distance from the camera (meters) instances still draw but cast no shadows: far scatter's
    /// shadows cost whole shadow-map passes and are mostly lost in the farthest cascade. 0 (the default) casts as far
    /// as they are drawn (<see cref="DrawDistance"/>). Scaled with the draw distance by the quality tier, like it. Pair
    /// it with the LOD group's <see cref="LodGroup.Shadows"/> (shadows from a coarser level) and
    /// <see cref="LodGroup.ImpostorShadows"/>.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters), Step(1)]
    public float ShadowDistance;

    /// <summary>Whether shadows darken the instances. On by default.</summary>
    public bool ReceiveShadows;

    /// <summary>
    /// Whether instances fade like a <see cref="CameraOccluder"/> while they are between a camera and its focus (trees
    /// in front of a third-person or top-down player), per camera, over <see cref="CameraOccluders.ScatterFadeTime"/>.
    /// Off by default. The test uses each instance's bounding sphere and the segments registered with
    /// <see cref="CameraOccluders"/>; shadows are kept.
    /// </summary>
    public bool FadeAsOccluder;

    /// <summary>
    /// The fraction of its pixels a blocking instance keeps, 0..1 (see <see cref="CameraOccluder.BlockingOpacity"/>).
    /// Default 0.3. Within <see cref="CameraOccluders.CutawayDistance"/> of the camera it is cut away completely.
    /// </summary>
    [Range(0, 1)]
    public float OccluderOpacity;

    /// <summary>Creates a prototype with the defaults (no geometry yet).</summary>
    public ScatterPrototype()
    {
        Lod = new LodGroup();
        Material = new Material();
        CastShadows = true;
        ReceiveShadows = true;
        OccluderOpacity = 0.3f;
    }

    /// <summary>A prototype drawing <paramref name="mesh"/> with <paramref name="material"/>.</summary>
    public static ScatterPrototype ForMesh(Mesh mesh, Material material, string? name = null)
    {
        var p = new ScatterPrototype { Name = name, Material = material };
        p.Lod.Level0 = new LodLevel(mesh, 0f);
        return p;
    }

    /// <summary>A prototype drawing <paramref name="model"/>.</summary>
    public static ScatterPrototype ForModel(Model model, string? name = null)
    {
        var p = new ScatterPrototype { Name = name };
        p.Lod.Level0 = new LodLevel(model, 0f);
        return p;
    }

    /// <summary>
    /// A prototype drawing <paramref name="model"/> through the LOD path: the model out to
    /// <paramref name="detailDistance"/> meters, then its <see cref="Impostors">impostor</see> (a billboard baked from the
    /// model) out to <paramref name="drawDistance"/>, dithering between them over a 10% band and out over the last 10%
    /// of the draw distance. The model casts shadows out to <paramref name="shadowDistance"/> (0: as far as it is drawn),
    /// the impostor beyond it a cheap billboard shadow. A model whose file has <c>_LOD0</c>, <c>_LOD1</c>... nodes can
    /// add its own levels between: <c>p.Lod.Level1 = new LodLevel(model, distance)</c>.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="detailDistance">How far (meters) the model itself is drawn; beyond it the impostor. Must be positive.</param>
    /// <param name="drawDistance">How far (meters) anything is drawn. At least <paramref name="detailDistance"/>.</param>
    /// <param name="shadowDistance">How far (meters) instances cast shadows at all (<see cref="ShadowDistance"/>); 0 as far as they are drawn.</param>
    /// <param name="name">A name for tools.</param>
    public static ScatterPrototype ForModel(Model model, float detailDistance, float drawDistance, float shadowDistance = 0f, string? name = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(detailDistance);
        ArgumentOutOfRangeException.ThrowIfLessThan(drawDistance, detailDistance);
        ArgumentOutOfRangeException.ThrowIfNegative(shadowDistance);
        var p = new ScatterPrototype { Name = name, DrawDistance = drawDistance, FadeDistance = drawDistance * 0.1f, ShadowDistance = shadowDistance };
        p.Lod.Metric = LodMetric.Distance;
        p.Lod.Level0 = new LodLevel(model, detailDistance);
        p.Lod.Impostor = true;
        p.Lod.ImpostorThreshold = drawDistance;
        p.Lod.FadeBand = 0.1f;
        return p;
    }
}

/// <summary>
/// Draws a <see cref="ScatterData"/> (a <c>.scatter</c> file: thousands of instances, chunked by area, not entities) with
/// the entity's transform. Each chunk is culled as a whole, then its instances one by one (frustum and
/// <see cref="ScatterPrototype.DrawDistance"/>); each visible instance picks its prototype's LOD level per camera, and the
/// levels are drawn instanced, in the lit pass and every shadow pass.
/// </summary>
/// <remarks>
/// <para>Paint the data with the editor's scatter brush (Window &gt; Scatter), or fill a <see cref="ScatterData"/> in code
/// (<see cref="ScatterPlacement"/>) and save it. Instances use the crossfade band or the hysteresis of their prototype's
/// LOD group, kept per camera, field and chunk.</para>
/// <para>Collision and navigation are separate: <c>Yeti.Physics3D</c>'s <c>ScatterColliders</c> and
/// <c>Yeti.Navigation</c>'s <c>ScatterNavGeometrySource</c> read the same data headlessly.</para>
/// </remarks>
public struct ScatterRenderer : IComponent
{
    /// <summary>The instances.</summary>
    public ScatterAsset Data;

    /// <summary>The prototypes the instances index. An instance whose index has no prototype isn't drawn.</summary>
    public ScatterPrototype[]? Prototypes;

    /// <summary>The layer (0..31) tested against <see cref="Camera3D.LayerMask"/>. 0 by default.</summary>
    [Range(0, 31)]
    public int Layer;

    /// <summary>Creates a renderer for <paramref name="data"/> with <paramref name="prototypes"/>.</summary>
    public ScatterRenderer(ScatterAsset data, params ScatterPrototype[] prototypes)
    {
        Data = data;
        Prototypes = prototypes;
    }
}

/// <summary>A prototype's culling data, resolved once per frame (world-independent).</summary>
internal struct ScatterBounds
{
    /// <summary>Whether the prototype has loaded geometry.</summary>
    public bool Valid;

    /// <summary>Its bounds center and radius in instance space (before the instance's transform).</summary>
    public Vector3 Center;
    public float Radius;

    /// <summary>The draw distance squared (meters²), or +∞.</summary>
    public float DrawDistanceSquared;

    /// <summary>The draw distance (meters), or +∞.</summary>
    public float DrawDistance;

    /// <summary>Where the distance fade starts (meters): the draw distance minus the fade band, or +∞ without a fade.</summary>
    public float FadeStart;

    public bool CastShadows;

    /// <summary>How far (meters) instances cast shadows, below the draw distance; 0 as far as they are drawn.</summary>
    public float ShadowDistance;

    /// <summary><see cref="ShadowDistance"/> squared (0 as far as they are drawn).</summary>
    public float ShadowDistanceSquared;

    /// <summary>
    /// A prototype's shadow reach for its (scaled) draw distance: <paramref name="shadowDistance"/> when it is positive
    /// and nearer, else 0 (as far as drawn).
    /// </summary>
    public static float ShadowReach(float shadowDistance, float drawDistance) =>
        shadowDistance > 0f && shadowDistance < drawDistance ? shadowDistance : 0f;

    /// <summary>Whether an instance <paramref name="distance"/> meters from the camera casts (within the shadow distance).</summary>
    public readonly bool CastsAt(float distance) => !(ShadowDistance > 0f) || distance <= ShadowDistance;
}

/// <summary>Pure per-instance scatter culling: frustum, draw distance and shadow flags. No GPU, no allocation.</summary>
internal static class ScatterCulling
{
    /// <summary>
    /// Writes the indices of the instances of a chunk that are visible into <paramref name="visible"/>: their prototype is
    /// valid (and casts shadows, for <paramref name="shadows"/>), they are within its draw distance (its shadow distance,
    /// for <paramref name="shadows"/>) of
    /// <paramref name="eye"/>, and their bounding sphere (the prototype's, through <paramref name="matrices"/> times
    /// <paramref name="field"/>) touches <paramref name="frustum"/>. Returns how many were written.
    /// <paramref name="layerDistances"/> and <paramref name="layerBit"/> apply the camera's
    /// <see cref="Camera3D.LayerCullDistances"/> per instance too, so a field's chunk that is partly in range only
    /// draws its instances that are.
    /// </summary>
    public static int Cull(ReadOnlySpan<ScatterInstance> instances, ReadOnlySpan<Matrix4x4> matrices, in Matrix4x4 field, bool identity,
        float fieldScale, ReadOnlySpan<ScatterBounds> prototypes, in Frustum frustum, Vector3 eye, bool shadows, Span<int> visible,
        float[]? layerDistances = null, uint layerBit = 0, float distanceScale = 1f, float density = 1f)
    {
        var n = 0;
        for (var i = 0; i < instances.Length && n < visible.Length; i++)
        {
            ref readonly var instance = ref instances[i];
            var p = instance.Prototype;
            if ((uint)p >= (uint)prototypes.Length) continue;
            ref readonly var proto = ref prototypes[p];
            if (!proto.Valid || (shadows && !proto.CastShadows)) continue;
            var world = identity ? matrices[i] : matrices[i] * field;
            var center = Vector3.Transform(proto.Center, world);
            var reach = shadows && proto.ShadowDistanceSquared > 0f ? proto.ShadowDistanceSquared : proto.DrawDistanceSquared;
            if (Vector3.DistanceSquared(center, eye) > reach * distanceScale * distanceScale) continue;
            if (!RenderQuality.KeepInstance(i, density)) continue; // the quality tier thins scatter evenly
            var radius = proto.Radius * (instance.Scale > 0 ? instance.Scale : 1f) * fieldScale;
            if (!frustum.Intersects(center, radius)) continue;
            if (!DistanceCulling.Visible(layerDistances, layerBit, eye, center, radius, distanceScale)) continue;
            visible[n++] = i;
        }
        return n;
    }
}

/// <summary>Pure scatter distance fade. No allocation.</summary>
internal static class ScatterFade
{
    /// <summary>
    /// The fade (0 none, 255 gone) of an instance at <paramref name="distance"/> from the camera: 0 before
    /// <see cref="ScatterBounds.FadeStart"/>, rising linearly to 255 at <see cref="ScatterBounds.DrawDistance"/>.
    /// </summary>
    public static byte ForDistance(in ScatterBounds bounds, float distance)
    {
        if (!(distance > bounds.FadeStart)) return 0;
        var band = bounds.DrawDistance - bounds.FadeStart;
        if (!(band > 0f)) return 255;
        return (byte)Math.Clamp((int)MathF.Round((distance - bounds.FadeStart) / band * 255f), 0, 255);
    }

    /// <summary>Two fades (0 none, 255 gone) applied together: the kept fractions multiply.</summary>
    public static byte Combine(byte a, byte b) => a == 0 ? b : b == 0 ? a : (byte)(255 - (255 - a) * (255 - b) / 255);

    /// <summary>The fade start for a prototype: <c>DrawDistance − FadeDistance</c> (≥ 0), or +∞ without a draw distance or fade.</summary>
    public static float Start(float drawDistance, float fadeDistance) =>
        drawDistance > 0f && fadeDistance > 0f ? MathF.Max(drawDistance - fadeDistance, 0f) : float.PositiveInfinity;
}

/// <summary>Pure scatter occluder test: an instance's fade target against the segments a camera sees. No allocation.</summary>
internal static class ScatterOccluders
{
    /// <summary>
    /// The fade (0 none, 255 gone) an instance with bounding sphere <paramref name="center"/>, <paramref name="radius"/>
    /// heads for: <c>1 − opacity</c> while a segment the current camera sees passes through it (thickened by
    /// <see cref="CameraOccluders.Radius"/>, stopping <see cref="CameraOccluders.TargetMargin"/> short of the focus), all
    /// the way when it is within <see cref="CameraOccluders.CutawayDistance"/> of that camera, else 0.
    /// </summary>
    public static byte Target(ReadOnlySpan<CameraOccluders.Segment> foci, CameraOccluders occluders, Vector3 center, float radius, float opacity)
    {
        if (foci.IsEmpty) return 0;
        var margin = MathF.Max(occluders.TargetMargin, 0f);
        var thick = radius + occluders.Radius;
        var cutaway = MathF.Max(occluders.CutawayDistance, 0f);
        var target = 0f;
        foreach (ref readonly var f in foci)
        {
            if (!occluders.Sees(f.Viewers)) continue;
            var a = f.Camera;
            var b = f.Target;
            var length = Vector3.Distance(a, b);
            if (length <= margin) continue;
            b = a + (b - a) * ((length - margin) / length);
            if (!OccluderMath.SegmentHitsSphere(a, b, center, thick)) continue;
            if (cutaway > 0f && Vector3.Distance(a, center) - radius <= cutaway) return 255;
            target = 1f - Math.Clamp(opacity, 0f, 1f);
        }
        return (byte)Math.Clamp((int)MathF.Round(target * 255f), 0, 255);
    }
}

/// <summary>Gathers <see cref="ScatterRenderer"/> chunks and draws their instances with LOD and impostors.</summary>
internal sealed class ScatterKind : RenderableKind3D<ScatterKind.Item>
{
    /// <summary>A chunk of a scatter field to draw.</summary>
    internal struct Item
    {
        public int Field;
        public ScatterChunk Chunk;
    }

    /// <summary>One scatter entity this frame.</summary>
    private sealed class Field
    {
        public int Entity;
        public Matrix4x4 World;
        public bool Identity;
        public float Scale;
        public ScatterPrototype[] Prototypes = [];
        public ScatterPrototype[] Resolved = []; // the prototypes with their shared materials' values
        public ScatterBounds[] Bounds = new ScatterBounds[8];
        public int[] MeshLevels = new int[8];
        public ImpostorAtlas?[] Atlases = new ImpostorAtlas?[8];
    }

    private AssetServer _assets = null!;
    private Meshes _meshes = null!;
    private Models _models = null!;
    private Textures _textures = null!;
    private float _detail; // the pixels per unit of the instance being added (texture streaming)
    private Lods _lods = null!;
    private ImpostorRenderer _impostors = null!;
    private LitShader _shader = null!;
    private RenderPipeline _pipeline = null!;
    private CameraOccluders? _occluders;
    private Time _time = null!;
    private Query<RenderMatrix, ScatterRenderer> _query = null!;
    private Field[] _fields = new Field[4];
    private int _fieldCount;
    private int[] _visible = new int[1024];
    private readonly LodView _view = new();
    private readonly LodBatches _batches = new();
    private readonly float[] _thresholds = new float[LodMath.MaxSlots];

    public override void Attach(App app, LitShader shader)
    {
        _assets = app.Resources.Get<AssetServer>();
        _meshes = app.Resources.Get<Meshes>();
        _models = app.Resources.Get<Models>();
        _textures = app.Resources.Get<Textures>();
        _lods = app.Resources.Get<Lods>();
        _view.Quality = app.Resources.TryGet<RenderQuality>(out var quality) ? quality : null;
        _impostors = app.Resources.Get<Impostors>().Renderer!;
        _pipeline = app.Resources.Get<RenderPipeline>();
        app.Resources.TryGet(out _occluders);
        _time = app.Time;
        _shader = shader;
        _query = app.World.Query<RenderMatrix, ScatterRenderer>();
    }

    public override void BeginView(in CameraView view) => _view.Begin(view);

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        _fieldCount = 0;
        var frame = _time.Frame;
        _impostors.BeginFrame(frame); // the bake budget
        if ((frame & 255) == 0) _view.States.Prune(frame - 512); // per-chunk LOD state of chunks long out of view
        foreach (var chunk in _query.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2; var ids = chunk.Entities.Ids;
            for (var i = 0; i < ms.Length; i++) AddField(queue, ms[i].Value, rs[i], ids[i]);
        }
    }

    // Resolves the prototypes' bounds and distances once, then queues each non-empty chunk as one item: the queue culls
    // chunks, and the draw culls and picks levels per instance. A chunk's sphere is grown by the largest prototype's reach.
    private void AddField(RenderQueue3D queue, in Matrix4x4 world, in ScatterRenderer renderer, int entity)
    {
        var prototypes = renderer.Prototypes;
        if (prototypes == null || prototypes.Length == 0 || !renderer.Data.IsValid) return;
        if (!_assets.TryGet<ScatterData>(renderer.Data.Id, out var data) || data == null || data.Count == 0) return;
        if (_fieldCount == _fields.Length) Array.Resize(ref _fields, _fields.Length * 2);
        var field = _fields[_fieldCount] ??= new Field();
        field.Entity = entity;
        field.World = world;
        field.Identity = world.IsIdentity;
        field.Scale = RenderQueue3D.MaxScale(world);
        if (_shader?.Materials is { } materials) prototypes = materials.Resolve(prototypes, ref field.Resolved);
        field.Prototypes = prototypes;
        if (field.Bounds.Length < prototypes.Length)
        {
            field.Bounds = new ScatterBounds[prototypes.Length];
            field.MeshLevels = new int[prototypes.Length];
            field.Atlases = new ImpostorAtlas?[prototypes.Length];
        }
        var reach = 0f;
        var anyShadows = false;
        for (var p = 0; p < prototypes.Length; p++)
        {
            ref readonly var proto = ref prototypes[p];
            ref var bounds = ref field.Bounds[p];
            bounds = default;
            field.Atlases[p] = null;
            var level0 = proto.Lod.Level0;
            BoundingSphere sphere;
            if (level0.Model.IsValid)
            {
                if (!_models.TryGet(level0.Model.Id, out var asset)) continue;
                sphere = asset.Bounds;
            }
            else if (!_meshes.TryGet(level0.Mesh.Id, out _, out sphere)) continue;
            bounds.Valid = true;
            bounds.Center = sphere.Center;
            bounds.Radius = sphere.Radius;
            bounds.CastShadows = proto.CastShadows;
            bounds.DrawDistanceSquared = proto.DrawDistance > 0 ? proto.DrawDistance * proto.DrawDistance : float.PositiveInfinity;
            bounds.DrawDistance = proto.DrawDistance > 0 ? proto.DrawDistance : float.PositiveInfinity;
            bounds.FadeStart = ScatterFade.Start(proto.DrawDistance, proto.FadeDistance);
            bounds.ShadowDistance = ScatterBounds.ShadowReach(proto.ShadowDistance, bounds.DrawDistance);
            bounds.ShadowDistanceSquared = bounds.ShadowDistance * bounds.ShadowDistance;
            field.MeshLevels[p] = proto.Lod.LevelCount;
            if (proto.Lod.Impostor && _lods.ImpostorsEnabled)
                field.Atlases[p] = level0.Model.IsValid ? _impostors.Request(ImpostorSource.Of(level0.Model))
                    : _impostors.Request(ImpostorSource.Of(level0.Mesh, proto.Material));
            reach = MathF.Max(reach, sphere.Center.Length() + sphere.Radius);
            anyShadows |= proto.CastShadows;
        }
        var index = _fieldCount++;
        foreach (var chunk in data.Chunks)
        {
            if (chunk.Count == 0) continue;
            var mid = (chunk.Min + chunk.Max) * 0.5f;
            var radius = (chunk.Max - chunk.Min).Length() * 0.5f + reach * chunk.MaxScale;
            var payload = AddPayload(new Item { Field = index, Chunk = chunk });
            queue.Add(Id, payload, renderer.Layer, (ulong)index, false, Vector3.Transform(mid, world), radius * field.Scale, anyShadows);
        }
    }

    /// <inheritdoc />
    /// <remarks>Only claims every prototype's textures: <see cref="DrawRun"/> reports the levels it draws, per instance.</remarks>
    public override void ReportTextures(int payload, TextureStreaming streaming, float pixelsPerUnit)
    {
        if (!streaming.Unclaimed) return;
        foreach (ref readonly var prototype in _fields[Payloads[payload].Field].Prototypes.AsSpan()) LodDraw.Claim(streaming, prototype, _models);
    }

    public override void Draw(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, false);

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, true);

    /// <inheritdoc />
    /// <remarks>Every instance of the chunk (no culling, no draw distance), at level <see cref="RayTracing.LodLevel"/> of its prototype (or the last mesh level).</remarks>
    public override void CollectRayTracing(int payload, RayTracingScene scene)
    {
        ref readonly var p = ref Payloads[payload];
        var field = _fields[p.Field];
        var instances = p.Chunk.Instances;
        var matrices = p.Chunk.Matrices;
        for (var i = 0; i < instances.Length; i++)
        {
            var proto = instances[i].Prototype;
            if (proto >= field.Prototypes.Length || !field.Bounds[proto].Valid) continue;
            ref readonly var prototype = ref field.Prototypes[proto];
            var slot = Math.Min(scene.Settings.LodLevel, Math.Max(1, field.MeshLevels[proto]) - 1);
            var world = field.Identity ? matrices[i] : matrices[i] * field.World;
            var level = prototype.Lod.GetLevel(slot);
            ref readonly var material = ref prototype.Material;
            if (level.Model.IsValid)
            {
                if (_models.TryGet(level.Model.Id, out var asset))
                    scene.AddModel(asset, slot, asset.Transform * world, Color.White, material.AlphaCutoff, material.TwoSided, false, Id);
            }
            else if (level.Mesh.IsValid && _meshes.TryGet(level.Mesh.Id, out var mesh, out _))
                scene.Add(mesh, world, RayTracingScene.SurfaceOf(material, _textures), Id);
        }
    }

    private void DrawRun(ReadOnlySpan<RenderItem3D> run, bool depth)
    {
        var payloads = Payloads;
        ref readonly var frustum = ref _pipeline.Pass.Frustum;
        _batches.Reset();
        _detail = 0f;
        var streaming = !depth && _textures.Streaming is { Reporting: true } reporting ? reporting : null;
        var frame = _time.Frame;
        // The occluder fade's step this frame (lit pass only: shadows are kept), and the segments this camera sees.
        var fadeStep = 0;
        var foci = ReadOnlySpan<CameraOccluders.Segment>.Empty;
        if (!depth && _occluders != null)
        {
            var time = _occluders.ScatterFadeTime;
            fadeStep = time > 0f ? Math.Clamp((int)MathF.Ceiling((float)_time.Delta / time * 255f), 0, 255) : 255;
            if (_occluders.Enabled) foci = _occluders.DrawnFoci;
        }
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref payloads[item.Payload];
            var field = _fields[p.Field];
            var chunk = p.Chunk;
            var instances = chunk.Instances;
            if (_visible.Length < instances.Length) _visible = new int[Math.Max(instances.Length, _visible.Length * 2)];
            var matrices = chunk.Matrices;
            var count = ScatterCulling.Cull(instances, matrices, field.World, field.Identity, field.Scale,
                field.Bounds.AsSpan(0, field.Prototypes.Length), frustum, _view.Position, depth, _visible, _view.LayerCullDistances, item.LayerBit, _view.CullScale, _view.Density);
            // Per instance, per camera: the last LOD level (hysteresis) and the occluder fade.
            var states = _view.States.Instances(field.Entity, chunk, instances.Length, frame);
            for (var v = 0; v < count; v++)
            {
                var i = _visible[v];
                ref readonly var instance = ref instances[i];
                var proto = instance.Prototype;
                ref readonly var prototype = ref field.Prototypes[proto];
                ref readonly var bounds = ref field.Bounds[proto];
                var world = field.Identity ? matrices[i] : matrices[i] * field.World;
                var levels = field.MeshLevels[proto];
                var atlas = field.Atlases[proto];
                var thresholds = _thresholds.AsSpan(0, LodMath.Thresholds(prototype.Lod, levels, atlas != null, _thresholds));
                var center = Vector3.Transform(bounds.Center, world);
                var radius = bounds.Radius * (instance.Scale > 0 ? instance.Scale : 1f) * field.Scale;
                var choice = _view.Choose(prototype.Lod, _lods, thresholds, center, radius, ref states.Levels[i], store: !depth);
                var owner = (p.Field << 16) | proto;
                if (depth)
                {
                    var slot = LodMath.ShadowSlot(choice.Fade > 0.5f ? choice.Next : choice.Slot, levels, prototype.Lod.Shadows);
                    if (slot == levels && prototype.Lod.ImpostorShadows == ImpostorShadows.None) continue;
                    AddSlot(owner, prototype, levels, atlas, slot, world, 127);
                    continue;
                }
                if (streaming != null) _detail = _view.PixelsPerUnit(center, radius) * (instance.Scale > 0 ? instance.Scale : 1f) * field.Scale;
                byte fade = 0;
                if (prototype.FadeAsOccluder && _occluders != null)
                {
                    ref var f = ref states.Fades[i];
                    var target = ScatterOccluders.Target(foci, _occluders, center, radius, prototype.OccluderOpacity);
                    f = (byte)(f < target ? Math.Min(target, f + fadeStep) : Math.Max(target, f - fadeStep));
                    fade = f;
                }
                if (bounds.FadeStart < bounds.DrawDistance)
                    fade = ScatterFade.Combine(fade, ScatterFade.ForDistance(bounds, Vector3.Distance(center, _view.Position)));
                AddSlot(owner, prototype, levels, atlas, choice.Slot, world, LodMath.WithOccluderFade(choice.PrimaryCode, fade));
                if (choice.Fade > 0 && choice.Next >= 0) AddSlot(owner, prototype, levels, atlas, choice.Next, world, LodMath.WithOccluderFade(choice.NextCode, fade));
            }
        }
        for (var b = 0; b < _batches.Count; b++)
        {
            var batch = _batches[b];
            ref readonly var prototype = ref _fields[batch.Owner >> 16].Prototypes[batch.Owner & 0xFFFF];
            if (streaming != null) LodDraw.Report(streaming, batch, prototype.Material, prototype.Material.Uniforms, _models, _meshes);
            switch (batch.Type)
            {
                case LodBatchType.Impostor:
                    _impostors.Draw(_shader, batch.Atlas!, batch.Instances, depth, prototype.ReceiveShadows);
                    break;
                case LodBatchType.Model:
                    if (_models.TryGet(batch.Asset, out var asset))
                        LodDraw.Model(_shader, asset, batch.Level, prototype.Material.Shader, prototype.Material.Uniforms, prototype.Material.AlphaCutoff,
                            prototype.Material.TwoSided, prototype.ReceiveShadows, batch.Instances, depth);
                    break;
                default:
                    if (_meshes.TryGet(batch.Asset, out var mesh, out _))
                        LodDraw.Mesh(_shader, _textures, mesh, prototype.Material, prototype.ReceiveShadows, batch.Instances, depth);
                    break;
            }
        }
    }

    private void AddSlot(int owner, in ScatterPrototype prototype, int levels, ImpostorAtlas? atlas, int slot, in Matrix4x4 world, byte code)
    {
        var color = LodDraw.WithCode(prototype.Material.Albedo, code);
        if (slot < levels)
        {
            var level = prototype.Lod.GetLevel(slot);
            if (level.Model.IsValid)
            {
                if (_models.TryGet(level.Model.Id, out var asset))
                    _batches.Add(owner, LodBatchType.Model, level.Model.Id, slot, null, asset.Transform * world, color, _detail);
            }
            else if (level.Mesh.IsValid) _batches.Add(owner, LodBatchType.Mesh, level.Mesh.Id, 0, null, world, color, _detail);
            return;
        }
        if (slot == levels && atlas != null) _batches.Add(owner, LodBatchType.Impostor, atlas.Id, 0, atlas, world, color);
    }
}
