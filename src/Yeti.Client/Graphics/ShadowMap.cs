using System.Numerics;
using Yeti.Backend;
using GlLimits = Yeti.Backend.Raylib.GlLimits;
using RlRenderTexture = Raylib_cs.RenderTexture2D;

namespace Yeti.Graphics;

/// <summary>A depth-only framebuffer used as a shadow atlas: its depth texture is what the lit shaders sample.</summary>
internal sealed class DepthAtlas
{
    private readonly AtlasAllocator _allocator = new();
    private readonly Func<int, int, bool> _create;

    public DepthAtlas() => _create = Ensure;

    public RlRenderTexture Target { get; private set; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>
    /// Makes sure the atlas holds a <paramref name="columns"/> × <paramref name="rows"/> grid of square tiles of up to
    /// <paramref name="resolution"/> texels, halving the tiles down to <paramref name="minResolution"/> if the driver
    /// can't allocate it (see <see cref="AtlasAllocator"/>). Returns the tile resolution allocated, or 0 for none.
    /// </summary>
    public int Allocate(int columns, int rows, int resolution, int minResolution) =>
        _allocator.Resolve(columns, rows, resolution, minResolution, _create);

    /// <summary>
    /// Creates (or recreates at a new size) the framebuffer: a depth-only target on the device (24-bit depth texture,
    /// nearest, clamped, as raylib's depth textures). False if the driver can't make one.
    /// </summary>
    private bool Ensure(int width, int height)
    {
        if (Target.Id != 0 && Width == width && Height == height) return true;
        Free();
        // BeginTextureMode takes the viewport from the colour texture's size, so the target's Texture carries the size
        // even without one.
        Target = GpuInterop.CreateRenderTexture(width, height, TextureFormat.None, TextureFormat.Depth24, default, name: "shadow atlas");
        if (Target.Id == 0) return false;
        Width = width;
        Height = height;
        return true;
    }

    public void Free()
    {
        if (Target.Id == 0) return;
        GpuInterop.DestroyRenderTexture(Target);
        Target = default;
        Width = Height = 0;
    }
}

/// <summary>
/// The directional light's cascaded shadow maps for one view: the cascades' light cameras (<see cref="Fit"/>) and the
/// atlas they render into, one square tile each. Re-rendered for each 3D camera that draws shadows.
/// </summary>
internal sealed class ShadowMap
{
    public readonly DepthAtlas Atlas = new();

    /// <summary>Whether the atlas holds this view's shadows (set by the renderer after drawing it).</summary>
    public bool Active;

    /// <summary>The cascades' light cameras, <see cref="CascadeCount"/> of them.</summary>
    public readonly ShadowFit[] Cascades = new ShadowFit[ShadowSettings.MaxCascades];

    public int CascadeCount, Columns, Rows, TileResolution;

    /// <summary>The far view depth (m) of each cascade.</summary>
    public Vector4 Splits;

    public float Strength, Distance, Blend;
    public int Kernel;
    public bool Debug;

    /// <summary>
    /// Fits the cascades around <paramref name="view"/>'s frustum up to the shadow distance and makes sure the atlas
    /// exists at the right size. False when shadows can't be drawn (no atlas, degenerate view).
    /// </summary>
    public bool Fit(in CameraView view, Vector3 lightDirection, in ShadowSettings settings, ReadOnlySpan<RenderItem3D> items)
    {
        var count = Math.Clamp(settings.Cascades, 1, ShadowSettings.MaxCascades);
        var resolution = Math.Clamp(settings.Resolution > 0 ? settings.Resolution : 2048, 256, 8192);
        var (columns, rows) = ShadowMath.Grid(count);
        resolution = Math.Min(resolution, ShadowMath.AtlasLimit(GlLimits.MaxTextureSize) / Math.Max(columns, rows));
        resolution = Atlas.Allocate(columns, rows, resolution, 256);
        if (resolution == 0) return false;
        Span<float> splits = stackalloc float[ShadowSettings.MaxCascades];
        if (!TryFitCascades(view, lightDirection, settings, resolution, items, Cascades, splits, out count)) return false;
        CascadeCount = count;
        Columns = columns;
        Rows = rows;
        TileResolution = resolution;
        Splits = new Vector4(splits[0], splits[1], splits[2], splits[3]);
        Strength = Math.Clamp(settings.Strength, 0f, 1f);
        Distance = Cascades[0].Distance;
        Blend = float.IsFinite(settings.CascadeBlend) ? Math.Clamp(settings.CascadeBlend, 0f, 0.5f) : 0f;
        Kernel = Math.Clamp(settings.Softness, 0, 2);
        Debug = settings.DebugCascades;
        return true;
    }

    /// <summary>
    /// Fits <c>settings.Cascades</c> (clamped to 1..4) cascades to <paramref name="view"/>: the practical split
    /// (<see cref="ShadowMath.Splits"/>) of the distance from the near plane to the shadow distance, then one
    /// <see cref="TryFitSlice"/> per slice. <paramref name="splits"/> receives each cascade's far view depth (unused
    /// entries repeat the last). The GL-free part of <see cref="Fit"/>.
    /// </summary>
    internal static bool TryFitCascades(in CameraView view, Vector3 lightDirection, in ShadowSettings settings, int resolution,
        ReadOnlySpan<RenderItem3D> items, Span<ShadowFit> fits, Span<float> splits, out int count)
    {
        count = Math.Clamp(settings.Cascades, 1, Math.Min(ShadowSettings.MaxCascades, Math.Min(fits.Length, splits.Length)));
        var distance = ShadowDistance(view, settings);
        ShadowMath.Splits(view.Near, distance, count, settings.CascadeSplitLambda, splits[..count]);
        for (var i = count; i < splits.Length; i++) splits[i] = splits[count - 1];
        var near = 0f; // the first slice starts at the camera's near plane
        for (var i = 0; i < count; i++)
        {
            if (!TryFitSlice(view, lightDirection, settings, resolution, items, near, splits[i], out fits[i])) return false;
            fits[i].Distance = distance;
            near = splits[i];
        }
        return true;
    }

    /// <summary>The shadow distance for a view: the setting, clamped to the camera's far plane.</summary>
    internal static float ShadowDistance(in CameraView view, in ShadowSettings settings) =>
        settings.Distance > 0 && float.IsFinite(settings.Distance) ? MathF.Min(settings.Distance, view.Far) : view.Far;

    /// <summary>
    /// One map fitted to <paramref name="view"/> up to the shadow distance, for a <paramref name="resolution"/>-texel map:
    /// a single cascade. Kept for tests and as the reference fit.
    /// </summary>
    internal static bool TryFit(in CameraView view, Vector3 lightDirection, in ShadowSettings settings, int resolution,
        ReadOnlySpan<RenderItem3D> items, out ShadowFit fit)
    {
        var distance = ShadowDistance(view, settings);
        var ok = TryFitSlice(view, lightDirection, settings, resolution, items, 0f, distance, out fit);
        fit.Distance = distance;
        return ok;
    }

    /// <summary>
    /// The light camera for the slice of <paramref name="view"/>'s frustum between view depths <paramref name="from"/>
    /// and <paramref name="to"/> (0 = the near plane): a texel-snapped bounding sphere of the slice, extended towards the
    /// light to include casters outside it. False for a degenerate view. <see cref="ShadowFit.Distance"/> is
    /// <paramref name="to"/>.
    /// </summary>
    internal static bool TryFitSlice(in CameraView view, Vector3 lightDirection, in ShadowSettings settings, int resolution,
        ReadOnlySpan<RenderItem3D> items, float from, float to, out ShadowFit fit)
    {
        fit = default;
        // The slice as a bounding sphere: its size doesn't change as the camera turns, so the shadows don't swim.
        if (!Matrix4x4.Invert(view.ViewProjection, out var inverse)) return false;
        Span<Vector3> corners = stackalloc Vector3[8];
        var center = Vector3.Zero;
        var k = 0;
        for (var y = -1; y <= 1; y += 2)
            for (var x = -1; x <= 1; x += 2)
            {
                var near = Unproject(inverse, x, y, -1f);
                var far = Unproject(inverse, x, y, 1f);
                var dn = Vector3.Dot(near - view.Position, view.Forward);
                var df = Vector3.Dot(far - view.Position, view.Forward);
                var span = df - dn;
                var t0 = span > 1e-6f ? Math.Clamp((from - dn) / span, 0f, 1f) : 0f;
                var t1 = span > 1e-6f ? Math.Clamp((to - dn) / span, 0f, 1f) : 1f;
                corners[k++] = near + (far - near) * t0;
                corners[k++] = near + (far - near) * t1;
            }
        foreach (var c in corners) center += c;
        center /= 8f;
        var radius = 0f;
        foreach (var c in corners) radius = MathF.Max(radius, Vector3.Distance(c, center));
        radius = MathF.Ceiling(radius * 16f) / 16f;
        if (!(radius > 0) || !float.IsFinite(radius)) return false;

        var up = MathF.Abs(lightDirection.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        // Snap the center to whole texels in light space, so moving the camera doesn't make shadow edges crawl.
        var texel = 2f * radius / resolution;
        var rotation = Matrix4x4.CreateLookAt(Vector3.Zero, lightDirection, up);
        Matrix4x4.Invert(rotation, out var unrotate);
        var local = Vector3.Transform(center, rotation);
        local.X = MathF.Floor(local.X / texel) * texel;
        local.Y = MathF.Floor(local.Y / texel) * texel;
        center = Vector3.Transform(local, unrotate);

        // Pull the light back far enough to include casters between it and the sphere. Only casters whose light-space
        // footprint overlaps the shadow map's square count: anything off to the side can't shadow it.
        var back = radius;
        foreach (ref readonly var item in items)
        {
            if (!item.CastShadows) continue;
            var offset = Vector3.TransformNormal(item.Center - center, rotation);
            var reach = radius + item.Radius;
            if (MathF.Abs(offset.X) > reach || MathF.Abs(offset.Y) > reach) continue;
            var along = Vector3.Dot(item.Center - center, lightDirection) - item.Radius;
            if (-along > back) back = -along;
        }
        back = MathF.Min(back, radius + 1000f);
        var depthRange = back + radius;

        fit.Center = center;
        fit.Radius = radius;
        fit.Texel = texel;
        fit.View = Matrix4x4.CreateLookAt(center - lightDirection * back, center, up);
        fit.Projection = CameraView.GlOrthographic(radius, radius, 0f, depthRange);
        fit.LightViewProjection = fit.View * fit.Projection;
        fit.DepthBias = MathF.Max(0f, settings.DepthBias) * texel / depthRange; // 0..1 depth units: the ortho depth spans depthRange
        fit.NormalBias = MathF.Max(0f, settings.NormalBias) * texel;
        fit.Strength = Math.Clamp(settings.Strength, 0f, 1f);
        fit.Distance = to;
        fit.Kernel = Math.Clamp(settings.Softness, 0, 2);
        return true;
    }

    private static Vector3 Unproject(in Matrix4x4 inverse, float x, float y, float z)
    {
        var v = Vector4.Transform(new Vector4(x, y, z, 1f), inverse);
        return new Vector3(v.X, v.Y, v.Z) / v.W;
    }

    public void Unload() => Atlas.Free();
}

/// <summary>The result of <see cref="ShadowMap.TryFitSlice"/>: one cascade's light camera and shader parameters.</summary>
internal struct ShadowFit
{
    /// <summary>Light view and orthographic projection, and their product, in System.Numerics row-vector order.</summary>
    public Matrix4x4 View, Projection, LightViewProjection;

    /// <summary>The texel-snapped center and the radius (m) of the bounding sphere the map covers, and one texel's size (m).</summary>
    public Vector3 Center;
    public float Radius, Texel;

    /// <summary>Shader parameters: depth bias in light depth units, normal bias in meters.</summary>
    public float DepthBias, NormalBias, Strength, Distance;

    public int Kernel;
}

/// <summary>
/// The spot and point light shadows of one view: an atlas of square tiles, spot lights first (one tile each, slot
/// <c>i</c> is tile <c>i</c>), then point lights (six tiles each, from tile <c>MaxShadowedSpotLights + 6 i</c>).
/// </summary>
internal sealed class LocalShadows
{
    public readonly DepthAtlas Atlas = new();

    public int Columns, Rows, TileResolution, SpotTiles;

    /// <summary>How many spot and point lights (the first of the view's selected lights) have their shadows in the atlas this view.</summary>
    public int SpotCount, PointCount;

    public LocalShadowFit[] Spots = [];
    public LocalShadowFit[] Points = [];

    public float DepthBias, NormalBias, Strength;
    public int Kernel;

    /// <summary>Sizes the slot arrays for the limits (once, at startup).</summary>
    public void Allocate(int maxSpots, int maxPoints)
    {
        Spots = new LocalShadowFit[maxSpots];
        Points = new LocalShadowFit[maxPoints];
        SpotTiles = maxSpots;
    }

    /// <summary>Makes sure the atlas exists for the limits at <paramref name="settings"/>' resolution.</summary>
    public bool Ensure(in ShadowSettings settings)
    {
        var tiles = Spots.Length + 6 * Points.Length;
        if (tiles == 0) return false;
        var (columns, rows) = ShadowMath.Grid(tiles);
        var resolution = Math.Clamp(settings.LocalResolution > 0 ? settings.LocalResolution : 512, 128, 4096);
        resolution = Math.Min(resolution, ShadowMath.AtlasLimit(GlLimits.MaxTextureSize) / Math.Max(columns, rows));
        resolution = Atlas.Allocate(columns, rows, resolution, 128);
        if (resolution == 0) return false;
        Columns = columns;
        Rows = rows;
        TileResolution = resolution;
        DepthBias = MathF.Max(0f, settings.DepthBias);
        NormalBias = MathF.Max(0f, settings.NormalBias);
        Strength = Math.Clamp(settings.Strength, 0f, 1f);
        Kernel = Math.Clamp(settings.Softness, 0, 2);
        return true;
    }

    /// <summary>The atlas tile of point light slot <paramref name="slot"/>'s first face.</summary>
    public int PointTile(int slot) => SpotTiles + 6 * slot;

    public void Unload() => Atlas.Free();
}

/// <summary>One spot light's (or point light face's) shadow camera.</summary>
internal struct LocalShadowFit
{
    /// <summary>View and perspective projection, and their product, in System.Numerics row-vector order.</summary>
    public Matrix4x4 View, Projection, ViewProjection;

    public float Near, Far;

    /// <summary>One texel's size in meters at 1 m from the light along its axis.</summary>
    public float TexelPerMeter;

    /// <summary>The first atlas tile.</summary>
    public int Tile;
}

/// <summary>
/// A shadow atlas drawn on the GPU device (M19 S7b): one depth-only render pass per atlas that clears it, every tile
/// (cascade, spot light, point light face) a viewport in it, with the tile's light camera (<see cref="ViewState.Shadow"/>).
/// Casters raylib still draws end the pass and the next device draw reopens it, loading the depth.
/// </summary>
internal static class ShadowAtlasPass
{
    /// <summary>
    /// Opens the atlas pass on <paramref name="depth"/> (its depth texture) for <paramref name="draws"/>, clearing it;
    /// false when the device has no open frame (nothing recorded).
    /// </summary>
    public static bool Begin(MeshDraw draws, IGpuDevice device, GpuTexture depth)
    {
        var size = device.Describe(depth);
        var whole = new RectI(0, 0, size.Width, size.Height);
        return draws.BeginDepthTarget(device, depth, ViewState.Shadow(Matrix4x4.Identity, Matrix4x4.Identity, whole));
    }

    /// <summary>Tile <paramref name="tile"/>'s viewport in an atlas <paramref name="columns"/> tiles wide (GL window coordinates: row 0 at the bottom).</summary>
    public static RectI Tile(int tile, int columns, int size) => new(tile % columns * size, tile / columns * size, size, size);

    /// <summary>Starts drawing tile <paramref name="tile"/> with the light camera <paramref name="lightView"/>, <paramref name="lightProjection"/>.</summary>
    public static void SetTile(MeshDraw draws, in Matrix4x4 lightView, in Matrix4x4 lightProjection, RectI tile) =>
        draws.SetView(ViewState.Shadow(lightView, lightProjection, tile));
}

/// <summary>Shadow math with no GPU: cascade splits, atlas layout, spot and point light cameras.</summary>
internal static class ShadowMath
{
    /// <summary>The largest atlas side, in texels, when the driver's limit can't be queried.</summary>
    public const int DefaultMaxAtlasSize = 8192;

    /// <summary>
    /// The largest atlas side for a driver reporting <paramref name="maxTextureSize"/> (<c>GL_MAX_TEXTURE_SIZE</c>):
    /// that value, or <see cref="DefaultMaxAtlasSize"/> when the query failed (0 or less). Never below 256.
    /// </summary>
    public static int AtlasLimit(int maxTextureSize) => maxTextureSize > 0 ? Math.Max(maxTextureSize, 256) : DefaultMaxAtlasSize;

    /// <summary>Texels kept around each local tile's 90° (or cone) region, so PCF taps at the edge stay in the tile.</summary>
    public const int TileBorder = 3;

    /// <summary>
    /// The practical split scheme: the far view depth of each of <c>far.Length</c> cascades between
    /// <paramref name="near"/> and <paramref name="distance"/>, blending a logarithmic and a uniform split by
    /// <paramref name="lambda"/> (0 uniform, 1 logarithmic; non-finite means 0.75). The last is exactly
    /// <paramref name="distance"/>, and they always increase.
    /// </summary>
    public static void Splits(float near, float distance, int count, float lambda, Span<float> far)
    {
        count = Math.Min(count, far.Length);
        if (count <= 0) return;
        near = float.IsFinite(near) && near > 1e-3f ? near : 1e-3f;
        distance = float.IsFinite(distance) && distance > near * 1.001f ? distance : near * 1.001f + 1e-3f;
        lambda = float.IsFinite(lambda) ? Math.Clamp(lambda, 0f, 1f) : 0.75f;
        var previous = near;
        for (var i = 1; i <= count; i++)
        {
            var f = (float)i / count;
            var log = near * MathF.Pow(distance / near, f);
            var uniform = near + (distance - near) * f;
            var split = i == count ? distance : lambda * log + (1f - lambda) * uniform;
            if (!(split > previous)) split = MathF.BitIncrement(previous);
            far[i - 1] = split;
            previous = split;
        }
    }

    /// <summary>
    /// A grid with room for <paramref name="tiles"/> square tiles: the smallest longest side, then the least area, then
    /// wider rather than taller. 1 → 1×1, 2 → 2×1, 3–4 → 2×2, 8 → 3×3.
    /// </summary>
    public static (int Columns, int Rows) Grid(int tiles)
    {
        if (tiles <= 1) return (1, 1);
        (int c, int r) best = (tiles, 1);
        for (var c = 1; c <= tiles; c++)
        {
            var r = (tiles + c - 1) / c;
            var side = Math.Max(c, r);
            var bestSide = Math.Max(best.c, best.r);
            if (side < bestSide || (side == bestSide && (c * r < best.c * best.r || (c * r == best.c * best.r && c > best.c))))
                best = (c, r);
        }
        return best;
    }

    /// <summary>Tile <paramref name="index"/>'s uv rectangle in a <paramref name="columns"/>×<paramref name="rows"/> grid: offset xy, scale zw.</summary>
    public static Vector4 TileRect(int index, int columns, int rows) =>
        new((float)(index % columns) / columns, (float)(index / columns) / rows, 1f / columns, 1f / rows);

    /// <summary>
    /// A spot light's shadow camera: looking along <paramref name="direction"/> from <paramref name="position"/>, its field
    /// of view the cone (<paramref name="cosOuter"/>, capped at 170°) plus <see cref="TileBorder"/> texels, from
    /// <paramref name="near"/> to <paramref name="range"/>.
    /// </summary>
    public static LocalShadowFit Spot(Vector3 position, Vector3 direction, float cosOuter, float range, float near, int resolution)
    {
        var outer = MathF.Acos(Math.Clamp(cosOuter, -1f, 1f));
        var tanHalf = MathF.Tan(MathF.Min(outer, 85f * MathF.PI / 180f)) * BorderScale(resolution);
        var halfFov = MathF.Min(MathF.Atan(tanHalf), 85f * MathF.PI / 180f);
        tanHalf = MathF.Tan(halfFov);
        var up = MathF.Abs(direction.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        var n = NearPlane(near, range);
        var view = Matrix4x4.CreateLookAt(position, position + direction, up);
        var projection = CameraView.GlPerspective(2f * halfFov, 1f, n, range);
        return new LocalShadowFit
        {
            View = view,
            Projection = projection,
            ViewProjection = view * projection,
            Near = n,
            Far = range,
            TexelPerMeter = 2f * tanHalf / resolution,
        };
    }

    /// <summary>The direction each point-light cube face looks: +X, -X, +Y, -Y, +Z, -Z (matches <c>YETI_FACE_DIR</c> in the shader).</summary>
    public static Vector3 FaceDirection(int face) => face switch
    {
        0 => Vector3.UnitX,
        1 => -Vector3.UnitX,
        2 => Vector3.UnitY,
        3 => -Vector3.UnitY,
        4 => Vector3.UnitZ,
        _ => -Vector3.UnitZ,
    };

    /// <summary>The up vector of each cube face's camera (matches <c>YETI_FACE_UP</c>).</summary>
    public static Vector3 FaceUp(int face) => face is 2 or 3 ? Vector3.UnitZ : Vector3.UnitY;

    /// <summary>The cube face whose 90° region contains <paramref name="offset"/> (from the light): the major axis.</summary>
    public static int Face(Vector3 offset)
    {
        var a = Vector3.Abs(offset);
        if (a.X >= a.Y && a.X >= a.Z) return offset.X > 0 ? 0 : 1;
        if (a.Y >= a.Z) return offset.Y > 0 ? 2 : 3;
        return offset.Z > 0 ? 4 : 5;
    }

    /// <summary>
    /// The projection scale of a cube face (1 / tan of its half field of view): a little under 1, so the 90° face has
    /// <see cref="TileBorder"/> texels of margin on every side.
    /// </summary>
    public static float PointScale(int resolution) => 1f / BorderScale(resolution);

    /// <summary>One point light cube face's camera.</summary>
    public static LocalShadowFit PointFace(Vector3 position, int face, float range, float near, int resolution)
    {
        var scale = PointScale(resolution);
        var n = NearPlane(near, range);
        var view = Matrix4x4.CreateLookAt(position, position + FaceDirection(face), FaceUp(face));
        var projection = CameraView.GlPerspective(2f * MathF.Atan(1f / scale), 1f, n, range);
        return new LocalShadowFit
        {
            View = view,
            Projection = projection,
            ViewProjection = view * projection,
            Near = n,
            Far = range,
            TexelPerMeter = 2f / (scale * resolution),
        };
    }

    private static float BorderScale(int resolution)
    {
        var r = Math.Max(resolution, 4 * TileBorder);
        return (float)r / (r - 2 * TileBorder);
    }

    private static float NearPlane(float near, float range) =>
        Math.Clamp(float.IsFinite(near) && near > 0 ? near : 0.1f, 0.01f, MathF.Max(0.01f, range * 0.5f));
}

/// <summary>
/// Which size a shadow atlas gets, with no GPU: the requested grid of tiles, halving the tile resolution when the driver
/// can't allocate it. A request that failed is remembered, with the step-down that worked for it (if any), so the
/// renderer doesn't retry a failing allocation every frame; asking for any other size (a new setting, more lights)
/// tries again from the top. One failure never disables shadows for good.
/// </summary>
internal sealed class AtlasAllocator
{
    private int _failedColumns, _failedRows, _failedResolution;

    /// <summary>The tile resolution that worked for the remembered failed request, or 0 if none did.</summary>
    private int _fallback;

    /// <summary>
    /// Returns the tile resolution allocated for a <paramref name="columns"/> × <paramref name="rows"/> grid of
    /// <paramref name="resolution"/>-texel tiles (that, or the largest halving of it no smaller than
    /// <paramref name="minResolution"/> that <paramref name="create"/>, given the atlas width and height, accepts),
    /// or 0 when nothing could be allocated.
    /// </summary>
    public int Resolve(int columns, int rows, int resolution, int minResolution, Func<int, int, bool> create)
    {
        if (columns <= 0 || rows <= 0 || resolution <= 0) return 0;
        minResolution = Math.Clamp(minResolution, 1, resolution);
        if (columns == _failedColumns && rows == _failedRows && resolution == _failedResolution)
        {
            // The same request as the one that failed: reuse what worked for it, never retry the sizes that didn't.
            if (_fallback > 0 && create(columns * _fallback, rows * _fallback)) return _fallback;
            _fallback = 0;
            return 0;
        }
        for (var r = resolution; r >= minResolution; r /= 2)
        {
            if (!create(columns * r, rows * r)) continue;
            if (r == resolution) _failedColumns = _failedRows = _failedResolution = 0;
            else Remember(r);
            return r;
        }
        Remember(0);
        return 0;

        void Remember(int fallback)
        {
            _failedColumns = columns;
            _failedRows = rows;
            _failedResolution = resolution;
            _fallback = fallback;
        }
    }
}
