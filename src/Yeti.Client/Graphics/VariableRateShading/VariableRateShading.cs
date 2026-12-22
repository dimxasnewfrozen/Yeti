using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>When variable-rate shading runs (<see cref="VariableRateShading.Mode"/>).</summary>
public enum VariableRateShadingMode
{
    /// <summary>Never (the default): every pixel of every camera is shaded.</summary>
    Off,

    /// <summary>
    /// When the quality tier allows it (<see cref="RenderQuality.VariableRateShading"/>: Low and Medium among the default
    /// tiers, where frame time matters more than the last bit of detail; not High or Ultra) and the device can.
    /// </summary>
    Auto,

    /// <summary>Whenever the device can, whatever the tier; elsewhere nothing, with one log line.</summary>
    On,
}

/// <summary>A fragment size of variable-rate shading: one shader invocation per 1×1, 2×2 or 4×4 pixels.</summary>
public enum ShadingRateLevel
{
    /// <summary>Every pixel shaded (full rate).</summary>
    Rate1x1,

    /// <summary>One invocation per 2×2 pixels (a quarter of the shading).</summary>
    Rate2x2,

    /// <summary>One invocation per 4×4 pixels (a sixteenth).</summary>
    Rate4x4,
}

/// <summary>
/// Variable-rate shading (M23b B4, D-077; docs/design/native-vulkan.md, step B4), a resource the client plugin adds
/// (insert your own before <c>ClientPlugin</c> to change the defaults). Where it runs, each 3D camera's scene pass shades
/// some regions at a coarser rate than one fragment per pixel: a compute pass before the camera builds a shading-rate image
/// (one texel per 16×16 pixels on the RTX 4060; the device decides) from last frame's picture, and the rasterizer reads it.
/// </summary>
/// <remarks>
/// <para><b>What goes coarse</b>, each source with its own switch, combined per axis by the coarsest:</para>
/// <list type="bullet">
/// <item><see cref="Contrast"/>: tiles whose last-frame luminance barely changes from pixel to pixel along an axis (a
/// smooth wall, the sky, a blurry distance); one sharp edge in a tile keeps it at full rate. The perceptual test of content-adaptive shading: a coarser rate's error,
/// estimated from the mean gradient, must stay under a share of the tile's brightness (Weber's law). Each axis is tested
/// on its own, so a tile with horizontal stripes can go 2×1.</item>
/// <item><see cref="Motion"/>: where last frame's motion vectors (cameras with temporal anti-aliasing) say the picture moves
/// fast: motion blur and the TAA history hide the loss. Motion also relaxes the contrast test.</item>
/// <item><see cref="Fog"/>: where volumetric fog (<see cref="Lighting.VolumetricFog"/>, when the camera has it) lets little
/// of the surface through, except in tiles with a sharp edge (when <see cref="Contrast"/> is on).</item>
/// <item><see cref="ScreenEdges"/> (off by default): a vignette from <see cref="EdgeStart"/> outwards.</item>
/// <item><see cref="Source"/>: the game's own bias per tile (<see cref="ShadingRateSource"/>).</item>
/// </list>
/// <para><b>Per draw:</b> the sky (<see cref="SkyRate"/>) and particles (<see cref="ParticleRate"/>) shade at most this
/// finely whatever the image says. Debug shapes, billboards and text drawn in the camera (<c>Draw</c>'s 3D commands) always
/// shade every pixel, and so does everything after the scene pass: the post stack, 2D, text and UI.</para>
/// <para><b>Depth and the G-buffer:</b> depth is tested and written per pixel at every rate (only the fragment shader runs
/// coarse), so GTAO, SSAO, SSR's depth tests, fog and TAA's depth rejection see full-rate depth. The motion vectors and the
/// reflections' surface are fragment outputs, so in a coarse tile they repeat across the fragment: TAA reprojects 2×2
/// blocks there, which the coarse tiles' low contrast or high motion already hide.</para>
/// <para><b>Where:</b> the native Vulkan backend on GPUs with <c>VK_KHR_fragment_shading_rate</c> (attachment and pipeline
/// rates: NVIDIA Turing and newer, AMD RDNA2 and newer, Intel Xe-HPG), for 3D cameras drawn off-screen (with a
/// <see cref="PostProcess"/> or a render target). SDL3, raylib, other GPUs and cameras straight on the window: nothing,
/// with one log line when it was wanted.</para>
/// <para>The debug switch <c>YETI_DEBUG_VRS_VIEW=1</c> draws each camera's rate image over its output: 1×1 clear, 2×1
/// and 1×2 blue, 2×2 green, 4×2 and 2×4 yellow, 4×4 red.</para>
/// </remarks>
public sealed class VariableRateShading
{
    private float _aggressiveness = 0.5f, _edgeStart = 0.7f;

    /// <summary>When it runs (default <see cref="VariableRateShadingMode.Off"/>: it trades detail for time, which is the game's call).</summary>
    public VariableRateShadingMode Mode { get; set; } = VariableRateShadingMode.Off;

    /// <summary>
    /// How readily tiles go coarse, 0..1 (default 0.5): it scales the contrast threshold (0.2 % to 2 % of a tile's
    /// brightness), the motion that counts as fast (24 down to 6 pixels per frame) and the fog's transmittance threshold
    /// (15 % up to 45 %).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Not in 0..1.</exception>
    public float Aggressiveness
    {
        get => _aggressiveness;
        set
        {
            if (!(value >= 0f && value <= 1f)) throw new ArgumentOutOfRangeException(nameof(value), value, "Aggressiveness is 0..1.");
            _aggressiveness = value;
        }
    }

    /// <summary>The coarsest rate the image may ask for (default <see cref="ShadingRateLevel.Rate2x2"/>, which TAA hides; 4×4 shows blocks on edges).</summary>
    public ShadingRateLevel MaxRate { get; set; } = ShadingRateLevel.Rate2x2;

    /// <summary>Whether low-contrast tiles go coarse (default true).</summary>
    public bool Contrast { get; set; } = true;

    /// <summary>Whether fast-moving tiles go coarse, on cameras with motion vectors (default true).</summary>
    public bool Motion { get; set; } = true;

    /// <summary>Whether tiles behind thick volumetric fog go coarse, on cameras with it (default true).</summary>
    public bool Fog { get; set; } = true;

    /// <summary>Whether the screen's edges go coarse (default false: a vignette suits a racing game more than a strategy game).</summary>
    public bool ScreenEdges { get; set; }

    /// <summary>
    /// Where the edges start going coarse, as a share of the distance from the viewport's centre to a corner, 0..1 (default
    /// 0.7); halfway from there to the corner they reach the next rate.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Not in 0..1.</exception>
    public float EdgeStart
    {
        get => _edgeStart;
        set
        {
            if (!(value >= 0f && value <= 1f)) throw new ArgumentOutOfRangeException(nameof(value), value, "EdgeStart is 0..1.");
            _edgeStart = value;
        }
    }

    /// <summary>The sky's own rate, a floor under the image's (default <see cref="ShadingRateLevel.Rate2x2"/>: a smooth gradient).</summary>
    public ShadingRateLevel SkyRate { get; set; } = ShadingRateLevel.Rate2x2;

    /// <summary>Particles' own rate, a floor under the image's (default <see cref="ShadingRateLevel.Rate2x2"/>: soft, blended, overdrawn).</summary>
    public ShadingRateLevel ParticleRate { get; set; } = ShadingRateLevel.Rate2x2;

    /// <summary>The game's per-tile bias, called for each camera each frame it runs; null for none.</summary>
    public ShadingRateSource? Source { get; set; }

    /// <summary>
    /// Whether this device can (the native Vulkan backend with <c>VK_KHR_fragment_shading_rate</c>). Known once the window is
    /// open; a game can hide the option where it is false.
    /// </summary>
    public bool Supported { get; internal set; }

    /// <summary>Whether it ran this frame (the mode, the tier and the device allow it).</summary>
    public bool Active { get; internal set; }

    /// <summary>The pixels on a side of one rate image texel on this device (0 where it can't run).</summary>
    public int TileSize { get; internal set; }

    /// <summary>The debug switch's environment variable: <c>YETI_DEBUG_VRS_VIEW=1</c> draws each camera's rate image over its output.</summary>
    public const string DebugViewVariable = "YETI_DEBUG_VRS_VIEW";

    /// <summary>
    /// An A/B switch's environment variable: <c>YETI_DEBUG_VRS=1</c> sets <see cref="Mode"/> to
    /// <see cref="VariableRateShadingMode.On"/> at startup (0 to <see cref="VariableRateShadingMode.Off"/>), for measuring a game
    /// that leaves it as it is.
    /// </summary>
    public const string EnableVariable = "YETI_DEBUG_VRS";

    /// <summary>Whether <see cref="DebugViewVariable"/> was set to 1 when the process first asked.</summary>
    internal static bool DebugView { get; } = Environment.GetEnvironmentVariable(DebugViewVariable) == "1";

    /// <summary>Applies <see cref="EnableVariable"/>'s value (null: nothing).</summary>
    internal void ApplySwitch(string? value)
    {
        if (value == "1") Mode = VariableRateShadingMode.On;
        else if (value == "0") Mode = VariableRateShadingMode.Off;
    }

    /// <summary>The backend rate of <paramref name="level"/>.</summary>
    internal static ShadingRate RateOf(ShadingRateLevel level) => level switch
    {
        ShadingRateLevel.Rate4x4 => ShadingRate.Rate4x4,
        ShadingRateLevel.Rate2x2 => ShadingRate.Rate2x2,
        _ => ShadingRate.Rate1x1,
    };
}

/// <summary>
/// The game's hook into variable-rate shading (<see cref="VariableRateShading.Source"/>): a bias per tile of a camera's
/// rate image, applied after the engine's heuristics. Mechanism, not policy: mark a HUD-covered corner, a scope's blurred
/// outside or a cutscene's letterbox coarser, or a face or a sign finer.
/// </summary>
public abstract class ShadingRateSource
{
    /// <summary>
    /// Writes <paramref name="tiles"/>' biases for this frame (they start at 0). Called on the main thread, once per 3D camera
    /// that runs variable-rate shading, before its rate image is built. Don't allocate here.
    /// </summary>
    public abstract void Write(ShadingRateTiles tiles);
}

/// <summary>
/// A camera's tiles for <see cref="ShadingRateSource.Write"/>: <see cref="Columns"/> × <see cref="Rows"/> tiles of
/// <see cref="TileSize"/> pixels from the top-left corner of the camera's target, each with a bias: steps of rate on both
/// axes added to what the heuristics chose (1: 1×1 → 2×2 → 4×4; -1 back; ±2 two steps), clamped to
/// 1×1..<see cref="VariableRateShading.MaxRate"/>.
/// </summary>
public readonly ref struct ShadingRateTiles
{
    private readonly Span<sbyte> _bias;

    internal ShadingRateTiles(Span<sbyte> bias, int columns, int rows, int tileSize, Entity camera, int viewportX, int viewportY, int viewportWidth, int viewportHeight)
    {
        _bias = bias;
        Columns = columns;
        Rows = rows;
        TileSize = tileSize;
        Camera = camera;
        ViewportX = viewportX;
        ViewportY = viewportY;
        ViewportWidth = viewportWidth;
        ViewportHeight = viewportHeight;
    }

    /// <summary>The camera entity.</summary>
    public Entity Camera { get; }

    /// <summary>Tiles across.</summary>
    public int Columns { get; }

    /// <summary>Tiles down.</summary>
    public int Rows { get; }

    /// <summary>Pixels on a side of a tile.</summary>
    public int TileSize { get; }

    /// <summary>The camera's viewport in its target, in pixels from the top-left corner: x.</summary>
    public int ViewportX { get; }

    /// <summary>The viewport's top.</summary>
    public int ViewportY { get; }

    /// <summary>The viewport's width.</summary>
    public int ViewportWidth { get; }

    /// <summary>The viewport's height.</summary>
    public int ViewportHeight { get; }

    /// <summary>The bias of the tile at <paramref name="column"/>, <paramref name="row"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside the grid.</exception>
    public int this[int column, int row]
    {
        get => _bias[Index(column, row)];
        set => _bias[Index(column, row)] = (sbyte)Math.Clamp(value, -2, 2);
    }

    /// <summary>Sets the bias of every tile a pixel rectangle of the target touches (clipped to the grid).</summary>
    public void SetPixels(int x, int y, int width, int height, int bias)
    {
        if (width <= 0 || height <= 0) return;
        int c0 = Math.Max(0, x / TileSize), r0 = Math.Max(0, y / TileSize);
        int c1 = Math.Min(Columns - 1, (x + width - 1) / TileSize), r1 = Math.Min(Rows - 1, (y + height - 1) / TileSize);
        var b = (sbyte)Math.Clamp(bias, -2, 2);
        for (var r = r0; r <= r1; r++)
            for (var c = c0; c <= c1; c++) _bias[r * Columns + c] = b;
    }

    /// <summary>Sets every tile's bias.</summary>
    public void Fill(int bias) => _bias.Fill((sbyte)Math.Clamp(bias, -2, 2));

    private int Index(int column, int row)
    {
        if ((uint)column >= (uint)Columns || (uint)row >= (uint)Rows) throw new ArgumentOutOfRangeException(nameof(column), $"Tile ({column}, {row}) is outside {Columns}×{Rows}.");
        return row * Columns + column;
    }
}
