using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// Billboard impostors: the farthest level of a <see cref="LodGroup"/> (or a scatter prototype), a camera-facing quad
/// showing the object from the nearest of <see cref="Views"/> pictures taken around its up axis. A resource added by
/// <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para><b>Baking.</b> The first time a group needs its impostor, its most detailed level is rendered off-screen from
/// <see cref="Views"/> directions around +Y (orthographic, framing its bounding sphere) into two atlases: albedo with
/// coverage, and model-space normals. Baked atlases are cached per source (model, or mesh and material) and shared by
/// every group using that source. A source's atlas is baked again when its model, mesh or texture reloads (its asset
/// revision changes), and freed when that asset is unloaded; a bake that failed is tried again after a reload.
/// <see cref="Clear"/> frees them all (to apply new settings). At most <see cref="MaxBakesPerFrame"/> atlases are baked
/// per frame; until a group's atlas is ready, it draws its last mesh level where the impostor would be.</para>
/// <para><b>Drawing.</b> Instanced, one quad per object turned about world up to face the camera, the two nearest views
/// blended, alpha-tested at <see cref="AlphaCutoff"/>, lit with the baked normals by the same lights and shadows as
/// meshes, and fogged. Shadows: a billboard facing the light (<see cref="ImpostorShadows"/>).</para>
/// <para><b>Why N views, not octahedral.</b> Seen from the side or a little above (trees, rocks, props on the ground),
/// N views around the up axis are sharp, cheap to bake and need no per-pixel parallax; octahedral impostors pay off
/// for objects seen from steep angles, which the farthest level of a ground scatter rarely is. Seen from straight
/// above, an N-view impostor shows its side view.</para>
/// </remarks>
public sealed class Impostors
{
    private int _views = 8, _resolution = 256, _maxBakes = 2;
    private float _cutoff = 0.5f;

    /// <summary>How many views around the up axis each impostor bakes, 3..32. Default 8. Applies to impostors baked afterwards.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 3..32.</exception>
    public int Views
    {
        get => _views;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 3);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 32);
            _views = value;
        }
    }

    /// <summary>The size of each view in the atlas, in pixels, 32..2048. Default 256. Applies to impostors baked afterwards.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 32..2048.</exception>
    public int Resolution
    {
        get => _resolution;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 32);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 2048);
            _resolution = value;
        }
    }

    /// <summary>The coverage below which impostor pixels (and their shadows) are cut away, 0.01..1. Default 0.5.</summary>
    public float AlphaCutoff
    {
        get => _cutoff;
        set => _cutoff = Math.Clamp(float.IsFinite(value) ? value : 0.5f, 0.01f, 1f);
    }

    /// <summary>
    /// The most impostor atlases baked in one frame, 1..64. Default 2: a scene with many impostor sources spreads the
    /// bakes over its first frames instead of stalling one (each bake renders its source <see cref="Views"/> × 2
    /// times); groups waiting for theirs draw their last mesh level meanwhile.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 1..64.</exception>
    public int MaxBakesPerFrame
    {
        get => _maxBakes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 64);
            _maxBakes = value;
        }
    }

    /// <summary>How many impostors are baked.</summary>
    public int Count => Renderer?.Count ?? 0;

    /// <summary>Frees every baked impostor; each is baked again the next time it is needed.</summary>
    public void Clear() => Renderer?.Clear();

    internal ImpostorRenderer? Renderer { get; set; }
}

/// <summary>What an impostor is baked from: a model, or a mesh with its material's texture, colour and cutout.</summary>
internal readonly record struct ImpostorSource(int Model, int Mesh, int Texture, Color Albedo, float Cutoff)
{
    public static ImpostorSource Of(Model model) => new(model.Id, 0, 0, Color.White, 0f);

    /// <summary>A mesh source: baked white (with the material's alpha), so the albedo tints it per instance like the mesh levels.</summary>
    public static ImpostorSource Of(Mesh mesh, in Material material) =>
        new(0, mesh.Id, material.Texture.Id, new Color(255, 255, 255, material.Albedo.A), material.AlphaCutoff);
}

/// <summary>One baked impostor: its two atlases and how the views are laid out.</summary>
internal sealed class ImpostorAtlas
{
    public DeviceTarget Albedo, Normal;
    /// <summary>Unique per bake in this session (a batch key).</summary>
    public int Id;
    public int Views, Columns, Rows, Resolution;
    public Vector3 Center;
    public float Radius;
    public float Cutoff;

    /// <summary>The inset of each tile's UVs from its edge (half a texel), so bilinear filtering doesn't read the next tile.</summary>
    public float Inset => 0.5f / Math.Max(1, Resolution);
}

/// <summary>Pure impostor math, mirrored by impostor.vert/frag: view directions, view selection and atlas tiles.</summary>
internal static class ImpostorMath
{
    /// <summary>The atlas grid for <paramref name="views"/> views: ceil(√n) columns.</summary>
    public static (int Columns, int Rows) Grid(int views)
    {
        var columns = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(views)));
        return (columns, (views + columns - 1) / columns);
    }

    /// <summary>The direction (model space, unit, horizontal) from the object toward the bake camera of view <paramref name="view"/>.</summary>
    public static Vector3 ViewDirection(int view, int views)
    {
        var angle = MathF.Tau * view / views;
        return new Vector3(MathF.Sin(angle), 0f, MathF.Cos(angle));
    }

    /// <summary>
    /// The two views to blend for a camera seen in direction <paramref name="toCamera"/> (model space, from the object):
    /// the view at or before its angle around +Y, the next one, and the weight of the next.
    /// </summary>
    public static (int A, int B, float T) Select(Vector3 toCamera, int views)
    {
        var angle = MathF.Atan2(toCamera.X, toCamera.Z);
        if (angle < 0) angle += MathF.Tau;
        var f = angle / MathF.Tau * views;
        var a = (int)MathF.Floor(f);
        var t = f - a;
        a %= views;
        if (a < 0) a += views;
        return (a, (a + 1) % views, t);
    }

    /// <summary>The UV rectangle of view <paramref name="view"/> in the atlas: (u, v) of its corner and its (width, height), all 0..1.</summary>
    public static Vector4 Tile(int view, int columns, int rows) =>
        new((float)(view % columns) / columns, (float)(view / columns) / rows, 1f / columns, 1f / rows);

    /// <summary>The atlas UV of <paramref name="uv"/> (0..1 across the quad) in view <paramref name="view"/>, inset by <paramref name="inset"/>.</summary>
    public static Vector2 AtlasUv(int view, Vector2 uv, int columns, int rows, float inset)
    {
        uv = Vector2.Clamp(uv, new Vector2(inset), new Vector2(1f - inset));
        var tile = Tile(view, columns, rows);
        return new Vector2(tile.X + uv.X * tile.Z, tile.Y + uv.Y * tile.W);
    }

    /// <summary>The bake camera of a view: looks at the bounds center from <c>2 × radius</c> along the view direction (System.Numerics order).</summary>
    public static Matrix4x4 BakeView(Vector3 center, float radius, int view, int views) =>
        Matrix4x4.CreateLookAt(center + ViewDirection(view, views) * (2f * radius), center, Vector3.UnitY);

    /// <summary>The bake projection: OpenGL-style orthographic, framing the bounding sphere (row-vector order).</summary>
    public static Matrix4x4 BakeProjection(float radius)
    {
        float near = 0.01f * radius, far = 4f * radius;
        var m = default(Matrix4x4);
        m.M11 = 1f / radius;
        m.M22 = 1f / radius;
        m.M33 = -2f / (far - near);
        m.M43 = -(far + near) / (far - near);
        m.M44 = 1f;
        return m;
    }
}

/// <summary>Bakes, caches and draws impostors (main thread; the GPU work only outside camera passes, for baking).</summary>
internal sealed class ImpostorRenderer(Impostors settings, Lighting lighting, Models models, Meshes meshes, Textures textures, ILogger log,
    Assets.AssetServer? assets = null)
{
    /// <summary>A source's bake: its atlas (null if baking failed), and the asset revisions it was baked from.</summary>
    private sealed class Entry
    {
        public ImpostorAtlas? Atlas;
        public long Revision;

        /// <summary>Baked while texture streaming still lacked mips the bake needs: baked again once they are there (M24 A7).</summary>
        public bool Coarse;
    }

    private readonly Dictionary<ImpostorSource, Entry> _atlases = [];
    private ImpostorSource[] _stale = new ImpostorSource[8];
    private long _frame = -1;
    private int _bakesThisFrame;
    private int _state; // 0 not loaded, 1 ready, -1 failed
    private GpuProgram? _lit, _depth, _bake;
    private int _depthCutoff, _depthCenter, _depthRadius, _depthViews, _depthGrid;
    private int _litCenter, _litRadius, _litViews, _litGrid;
    private int _bakeCutoff, _bakeNormals;
    private MeshData? _quad;
    private DrawMaterial _material;
    private int _nextId;

    /// <summary>The impostors' vertex stage (the lit and the depth program's).</summary>
    public const string VertexFile = "impostor.vert";

    /// <summary>The define of the depth program's vertex stage.</summary>
    public const string ShadowDefine = "#define SHADOW_PASS 1\n";

    /// <summary>The lit, depth and bake programs (tests), or null before <see cref="Ready"/>.</summary>
    internal (GpuProgram? Lit, GpuProgram? Depth, GpuProgram? Bake) Programs => (_lit, _depth, _bake);

    public int Count
    {
        get
        {
            var n = 0;
            foreach (var e in _atlases.Values)
                if (e.Atlas != null) n++;
            return n;
        }
    }

    /// <summary>The quad impostors draw (M22 S7: GPU foliage's draw table needs its index count); null until <see cref="Ready"/>.</summary>
    internal MeshGpu? QuadGpu => Ready ? _quad?.Gpu : null;

    /// <summary>Whether the impostor shaders compiled (compiling them on first call).</summary>
    public bool Ready
    {
        get
        {
            if (_state == 0) Load();
            return _state > 0;
        }
    }

    private void Load()
    {
        _state = -1;
        var defines = lighting.FreezeDefines();
        var vert = LitShader.ReadResource(VertexFile);
        _lit = GpuProgram.Compile(vert, LitShader.ReadResource("impostor.frag"), defines, "impostor", out var litLog);
        _depth = GpuProgram.Compile(LitShader.InjectDefines(vert, ShadowDefine), LitShader.ReadResource("impostor_depth.frag"), defines,
            "impostor depth", out var depthLog);
        _bake = GpuProgram.Compile(LitShader.ReadResource("impostor_bake.vert"), LitShader.ReadResource("impostor_bake.frag"), "", "impostor bake", out var bakeLog);
        if (_lit == null || _depth == null || _bake == null)
        {
            log.LogWarning("The impostor shaders failed to compile; impostor levels draw nothing. {Log}", litLog + depthLog + bakeLog);
            _lit?.Release();
            _depth?.Release();
            _bake?.Release();
            _lit = _depth = _bake = null;
            return;
        }
        _litCenter = _lit.Find("impostorCenter");
        _litRadius = _lit.Find("impostorRadius");
        _litViews = _lit.Find("impostorViews");
        _litGrid = _lit.Find("impostorGrid");
        _depthCutoff = _depth.Find("alphaCutoff");
        _depthCenter = _depth.Find("impostorCenter");
        _depthRadius = _depth.Find("impostorRadius");
        _depthViews = _depth.Find("impostorViews");
        _depthGrid = _depth.Find("impostorGrid");
        _bakeCutoff = _bake.Find("alphaCutoff");
        _bakeNormals = _bake.Find("bakeNormals");
        // M23b B5b: on the native device's full tier the three programs draw through their v2 twins (the impostor records:
        // the mesh record plus the atlas's values; the bake's plus its page). The lit twin has no ray-traced variant:
        // impostors keep the shadow maps and image-based ambient, as on v1. The atlas keeps v1's layout (D-077 A6b
        // decision 2): the bake draws with the same unflipped projection in the same v1-convention passes.
        if (LitInterface2.AttachTwin(_lit, V2ProgramKind.Lit, false, VertexFile, "impostor.frag", defines, "impostor (v2)", log, LitInterface2.Impostor))
            _lit.V2!.Source = null;
        LitInterface2.AttachTwin(_depth, V2ProgramKind.Depth, false, VertexFile, "impostor_depth.frag", defines, "impostor depth (v2)", log,
            LitInterface2.Impostor, ShadowDefine);
        LitInterface2.AttachTwin(_bake, V2ProgramKind.Plain, false, "impostor_bake.vert", "impostor_bake.frag", "", "impostor bake (v2)", log,
            LitInterface2.ImpostorBake);
        // texture1 (the normal atlas) is map 1, on unit 1.
        _quad = Meshes.Generated(GpuInterop.Importers.GenerateMesh(MeshPrimitive.Plane, 2f, 2f, 0, 1, 1));
        _material = DrawMaterial.Default(GpuInterop.Device.White);
        _state = 1;
    }

    /// <summary>
    /// Starts frame <paramref name="frame"/> (each gathering kind calls it; only the first call a frame counts): resets the
    /// bake budget and frees the atlases of sources whose asset was unloaded.
    /// </summary>
    public void BeginFrame(long frame)
    {
        if (frame == _frame) return;
        _frame = frame;
        _bakesThisFrame = 0;
        if (_atlases.Count == 0) return;
        var stale = 0;
        foreach (var (source, _) in _atlases)
        {
            if (Loaded(source)) continue;
            if (stale == _stale.Length) Array.Resize(ref _stale, stale * 2);
            _stale[stale++] = source;
        }
        for (var i = 0; i < stale; i++) Evict(_stale[i]);
    }

    /// <summary>Tests: bake, loaded and revision without a GL context or loaded assets.</summary>
    internal sealed class TestHooks
    {
        public Func<ImpostorSource, ImpostorAtlas?> Bake = _ => new ImpostorAtlas();
        public Func<ImpostorSource, bool> Loaded = _ => true;
        public Func<ImpostorSource, long> Revision = _ => 0;
    }

    /// <summary>Set by tests: replaces the GPU bake and the asset lookups.</summary>
    internal TestHooks? Hooks { get; set; }

    /// <summary>
    /// The baked impostor of <paramref name="source"/>, baking it now if needed and the frame's budget
    /// (<see cref="Impostors.MaxBakesPerFrame"/>) allows (call outside camera passes: during gather). Null while its
    /// geometry isn't loaded, while it waits for the budget, or if baking failed (tried again once the source's assets
    /// change). A source whose model, mesh or texture reloaded is baked again.
    /// </summary>
    public ImpostorAtlas? Request(in ImpostorSource source)
    {
        var revision = Revision(source);
        if (_atlases.TryGetValue(source, out var entry))
        {
            if (entry.Revision == revision && !(entry.Coarse && CanBake() && TexturesReady(source))) return entry.Atlas;
            // Reloaded since the bake (or the failed try): bake again when the budget allows; the old atlas meanwhile.
            if (!CanBake()) return entry.Atlas;
            Evict(source);
        }
        if (!CanBake() || (Hooks == null && !Ready)) return null;
        ImpostorAtlas? atlas;
        bool failed;
        if (Hooks != null)
        {
            atlas = Hooks.Bake(source);
            failed = atlas == null;
        }
        else atlas = Bake(source, out failed);
        if (atlas == null && !failed) return null; // not loaded yet: try again next frame (no budget used)
        _bakesThisFrame++;
        _atlases[source] = new Entry { Atlas = atlas, Revision = revision, Coarse = !TexturesReady(source) };
        return atlas;
    }

    /// <summary>Whether the mips a bake of <paramref name="source"/> samples are there, asking <see cref="TextureStreaming"/> for them.</summary>
    private bool TexturesReady(in ImpostorSource source)
    {
        if (textures.Streaming is not { Reporting: true } streaming || Hooks != null) return true;
        if (source.Model > 0)
            return !models.TryGet(source.Model, out var model) || streaming.ReadyToBake(source, model, null, model.Bounds.Radius, settings.Resolution);
        return !meshes.TryGet(source.Mesh, out var mesh, out var bounds) || streaming.ReadyToBake(source, null, mesh, bounds.Radius, settings.Resolution);
    }

    private bool CanBake() => _bakesThisFrame < settings.MaxBakesPerFrame;

    /// <summary>The baked impostor of <paramref name="source"/>, if baked; never bakes (safe inside a pass).</summary>
    public ImpostorAtlas? Peek(in ImpostorSource source) => _atlases.TryGetValue(source, out var entry) ? entry.Atlas : null;

    /// <summary>The revisions of a source's assets folded into one value: it changes when any of them reloads.</summary>
    private long Revision(in ImpostorSource source)
    {
        if (Hooks != null) return Hooks.Revision(source);
        if (assets == null) return 0;
        long r = source.Model > 0 ? assets.GetRevision(source.Model) : assets.GetRevision(source.Mesh);
        if (source.Texture > 0) r = r * 1_000_003 + assets.GetRevision(source.Texture);
        return r;
    }

    /// <summary>Whether a source's geometry is still loaded.</summary>
    private bool Loaded(in ImpostorSource source) =>
        Hooks != null ? Hooks.Loaded(source) : source.Model > 0 ? models.TryGet(source.Model, out _) : meshes.TryGet(source.Mesh, out _, out _);

    private void Evict(in ImpostorSource source)
    {
        if (!_atlases.Remove(source, out var entry)) return;
        if (entry.Atlas != null) Free(entry.Atlas);
    }

    private ImpostorAtlas? Bake(in ImpostorSource source, out bool failed)
    {
        failed = false;
        BoundingSphere bounds;
        ModelAsset? model = null;
        MeshData? mesh = null;
        if (source.Model > 0)
        {
            if (!models.TryGet(source.Model, out model)) return null;
            bounds = model.Bounds;
        }
        else if (!meshes.TryGet(source.Mesh, out mesh, out bounds)) return null;
        if (!(bounds.Radius > 0)) return null;

        var views = settings.Views;
        var resolution = settings.Resolution;
        var (columns, rows) = ImpostorMath.Grid(views);
        var max = ShadowMath.AtlasLimit(ShadowMath.MaxTextureSize);
        while (resolution > 32 && (resolution * columns > max || resolution * rows > max)) resolution /= 2;
        var atlas = new ImpostorAtlas
        {
            Id = ++_nextId,
            Views = views,
            Columns = columns,
            Rows = rows,
            Resolution = resolution,
            Center = bounds.Center,
            Radius = bounds.Radius,
            Cutoff = settings.AlphaCutoff,
            Albedo = AtlasTarget(resolution * columns, resolution * rows, "impostor albedo"),
            Normal = AtlasTarget(resolution * columns, resolution * rows, "impostor normals"),
        };
        if (atlas.Albedo.Color.IsNull || atlas.Normal.Color.IsNull)
        {
            Free(atlas);
            log.LogWarning("Could not create an impostor atlas of {Width}x{Height}.", resolution * columns, resolution * rows);
            failed = true;
            return null;
        }
        if (BakeOnDevice(atlas, model, mesh, source, bounds, views, columns, resolution)) return atlas;
        Free(atlas); // no device frame (or a camera is open): try again next frame
        return null;
    }

    /// <summary>The 3D drawer the bake renders through on the device (set by the client plugin; M19 S7d).</summary>
    internal MeshDraw? Draws { get; set; }

    /// <summary>
    /// The bake through device passes (M19 S7d): per atlas page one render pass that clears it (transparent, depth 1),
    /// then each view into its tile with the bake shader, both faces, depth-tested, as raylib drew it. The projection is
    /// not flipped: the atlas keeps the row order raylib's bake gave it, which the impostor shaders sample. False (nothing
    /// drawn) when there is no device frame or a camera is open.
    /// </summary>
    private bool BakeOnDevice(ImpostorAtlas atlas, ModelAsset? model, MeshData? mesh, in ImpostorSource source, BoundingSphere bounds,
        int views, int columns, int resolution)
    {
        var draws = Draws;
        if (draws == null || draws.InCamera || !GpuInterop.HasDevice || GpuInterop.Commands(GpuInterop.Device) == null) return false;
        if (model == null && mesh?.Gpu == null) return false;
        var (albedoColor, albedoDepth) = (atlas.Albedo.Color, atlas.Albedo.Depth);
        var (normalColor, normalDepth) = (atlas.Normal.Color, atlas.Normal.Depth);
        Span<TextureBinding> bindings = stackalloc TextureBinding[MeshDraw.MaterialMaps];
        var texture = model == null && source.Texture != 0 ? textures.Resolve(source.Texture) : default;

        var device = GpuInterop.Device;
        var projection = ImpostorMath.BakeProjection(bounds.Radius);
        var width = resolution * columns;
        var height = resolution * atlas.Rows;
        for (var pass = 0; pass < 2; pass++)
        {
            var target = pass == 0 ? atlas.Albedo : atlas.Normal;
            if (!draws.BeginCamera(device, pass == 0 ? albedoColor : normalColor, pass == 0 ? albedoDepth : normalDepth, new RectI(0, 0, width, height),
                    BakeView(device, bounds, projection, 0, views, columns, resolution), fullTarget: true, clearColor: new Color(0, 0, 0, 0)))
                return pass > 0; // (the device frame can't close between the two pages)
            _bake!.Set(_bakeNormals, pass);
            for (var v = 0; v < views; v++)
            {
                draws.SetView(BakeView(device, bounds, projection, v, views, columns, resolution));
                if (model != null) BakeModelOnDevice(draws, model, bindings);
                else BakeMeshOnDevice(draws, mesh!, source, texture);
            }
            draws.EndCamera();
            GpuInterop.MipmapTrilinear(target); // raylib's GenTextureMipmaps + trilinear, on the device
        }
        return true;
    }

    /// <summary>The view of bake tile <paramref name="v"/>: its viewport in the atlas, unflipped (see <see cref="BakeOnDevice"/>).</summary>
    private static ViewState BakeView(IGpuDevice device, BoundingSphere bounds, in Matrix4x4 projection, int v, int views, int columns, int resolution)
    {
        var view = ImpostorMath.BakeView(bounds.Center, bounds.Radius, v, views);
        var tile = new RectI(v % columns * resolution, v / columns * resolution, resolution, resolution);
        return ViewState.Create(view, projection, offscreen: false, device.Conventions, tile, null);
    }

    private void BakeModelOnDevice(MeshDraw draws, ModelAsset asset, Span<TextureBinding> bindings)
    {
        var native = asset.Native;
        var transform = Matrix4x4.Transpose(asset.Transform);
        for (var i = 0; i < native.MeshCount; i++)
        {
            if (!asset.InLod(i, 0) || native.Meshes[i].Gpu is not { } gpu) continue;
            var material = ModelRendererKind.MeshMaterial(native, i);
            _bake!.Set(_bakeCutoff, asset.Cutoff(ModelRendererKind.MaterialIndex(native, i)));
            var count = MeshDraw.MaterialBindings(material, MeshDraw.MaterialMaps, bindings);
            draws.Draw(gpu, _bake, transform, material.AlbedoColor, bindings[..count], twoSided: true);
        }
    }

    private void BakeMeshOnDevice(MeshDraw draws, MeshData mesh, in ImpostorSource source, TextureView texture)
    {
        if (mesh.Gpu is not { } gpu) return;
        _bake!.Set(_bakeCutoff, source.Cutoff);
        Span<TextureBinding> binding = [new(TextureUnits.Albedo, texture.IsValid ? texture.Handle : GpuInterop.Device.White)];
        draws.Draw(gpu, _bake, Matrix4x4.Identity, source.Albedo with { A = 255 }, binding, twoSided: true);
    }

    /// <summary>
    /// Draws <paramref name="instances"/> (model matrices of the objects, before the model's root transform; tints in
    /// RGB, crossfade codes in alpha) as impostors of <paramref name="atlas"/>: lit, or into the current shadow tile.
    /// </summary>
    public void Draw(LitShader lit, ImpostorAtlas atlas, ReadOnlySpan<InstanceData> instances, bool depth, bool receiveShadows)
    {
        if (instances.IsEmpty || !Ready) return;
        var material = Setup(lit, atlas, depth, receiveShadows, out var program);
        // M19 S7d: inside a camera or shadow atlas on the device, both faces (the pipeline's culling).
        LodDraw.Instanced(lit, _quad!, material, program, true, instances, twoSided: true);
    }

    /// <summary>
    /// <see cref="Draw"/> with the instances and their count written on the GPU (M22 S7, GPU foliage): one indirect draw
    /// of <paramref name="source"/>'s first entry.
    /// </summary>
    public void DrawIndirect(LitShader lit, ImpostorAtlas atlas, in IndirectInstances source, bool depth, bool receiveShadows)
    {
        if (!Ready) return;
        var material = Setup(lit, atlas, depth, receiveShadows, out var program);
        LodDrawIndirect.Instanced(lit, _quad!, material, program, true, source, twoSided: true);
    }

    /// <summary>The program (with the atlas's uniforms pushed) and material of an impostor draw.</summary>
    private DrawMaterial Setup(LitShader lit, ImpostorAtlas atlas, bool depth, bool receiveShadows, out GpuProgram program)
    {
        var grid = new Vector4(atlas.Columns, atlas.Rows, atlas.Inset, 0f);
        var center = atlas.Center;
        var radius = atlas.Radius;
        var views = atlas.Views;
        var cutoff = atlas.Cutoff;
        if (depth)
        {
            program = _depth!;
            var w = program.Begin();
            w.Set(_depthCenter, center);
            w.Set(_depthRadius, radius);
            w.Set(_depthViews, views);
            w.Set(_depthGrid, grid);
            w.Set(_depthCutoff, cutoff);
            Push(lit, program, w);
        }
        else
        {
            program = _lit!;
            var litProgram = lit.Use(program); // this camera's lights, shadows and fog
            litProgram.SetSurface(0f, false, receiveShadows, cutoff, fade: true);
            var w = program.Begin();
            w.Set(_litCenter, center);
            w.Set(_litRadius, radius);
            w.Set(_litViews, views);
            w.Set(_litGrid, grid);
            Push(lit, program, w);
        }
        var material = _material;
        material.Maps[0].Texture = atlas.Albedo.Color;
        material.Maps[0].Color = Color.White;
        material.Maps[1].Texture = depth ? default : atlas.Normal.Color;
        return material;
    }

    /// <summary>
    /// Pushes an impostor program's atlas values, or (M23b B5b) keeps them in its block when its v2 twin draws them: the
    /// twin copies the block into each draw's record.
    /// </summary>
    private static void Push(LitShader lit, GpuProgram program, scoped in UniformWriter w)
    {
        if (program.V2 != null && lit.MeshDraw.DrawsV2) program.Stage(w);
        else program.Push(w);
    }

    public void Clear()
    {
        foreach (var entry in _atlases.Values)
            if (entry.Atlas != null) Free(entry.Atlas);
        _atlases.Clear();
    }

    /// <summary>
    /// One atlas page: raylib's <c>LoadRenderTexture</c> (RGBA8 colour, nearest and repeating until baked, and depth) on
    /// the device, with room for the mip chain the bake generates.
    /// </summary>
    private static DeviceTarget AtlasTarget(int width, int height, string name) =>
        GpuInterop.HasDevice
            ? GpuInterop.CreateTarget(width, height, TextureFormat.Rgba8, TextureFormat.Depth24, new SamplerDesc(Filter.Nearest, Filter.Nearest),
                GpuInterop.FullMipLevels(width, height), name)
            : default;

    private static void Free(ImpostorAtlas atlas)
    {
        GpuInterop.Destroy(atlas.Albedo);
        GpuInterop.Destroy(atlas.Normal);
        atlas.Albedo = atlas.Normal = default;
    }

    public void Unload()
    {
        Clear();
        if (_state > 0)
        {
            _lit?.Release();
            _depth?.Release();
            _bake?.Release();
            _lit = _depth = _bake = null;
            if (_quad != null) GpuInterop.Destroy(_quad);
            _quad = null;
            _material = default;
        }
        _state = 0;
    }
}
