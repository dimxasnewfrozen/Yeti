using System.Numerics;

namespace Yeti.Graphics;

/// <summary>How the built-in 3D shaders light surfaces (<see cref="Lighting.Model"/>).</summary>
public enum LightingModel
{
    /// <summary>
    /// Physically based: metallic-roughness materials with GGX specular (Cook-Torrance: Smith-GGX correlated
    /// visibility, Schlick Fresnel) and an energy-conserving Lambert diffuse, normal, occlusion and emission maps, and
    /// image-based lighting from the sky and the <see cref="ReflectionProbe"/>s. Lights are computed in linear light
    /// from the engine's display colours, so a surface facing a light keeps the brightness <see cref="Classic"/> gives
    /// it. The default.
    /// </summary>
    Pbr,

    /// <summary>
    /// The original look, from before PBR became the default: Lambert diffuse plus a little Blinn-Phong specular and the
    /// hemispheric ambient, in display values. Ignores the PBR material inputs and the image-based lighting.
    /// </summary>
    Classic,
}

/// <summary>
/// Image-based lighting settings (<see cref="Lighting.Ibl"/>): the sky of the first 3D camera that has a
/// <see cref="Sky"/> is captured into an environment map and prefiltered (irradiance, and a specular map per roughness
/// level); <see cref="LightingModel.Pbr"/> surfaces take their indirect light from it instead of the hemispheric
/// <see cref="Lighting.Ambient"/>. Without a sky, or with IBL off, the hemispheric ambient stays.
/// </summary>
/// <remarks>
/// The bake runs on the GPU in fragment passes (every backend), over two frames: the sky is captured, then filtered. It
/// starts again only when the sky changes (its colours, sun, images, exposure or fog), at most every
/// <see cref="MinFramesBetweenBakes"/> frames, so a running time of day costs about two small passes per bake and never
/// waits for the GPU. Create it with <c>new ImageBasedLighting()</c> for the defaults; <c>default</c> turns it off.
/// </remarks>
public struct ImageBasedLighting
{
    /// <summary>Whether the sky lights PBR surfaces. On by default.</summary>
    public bool Enabled;

    /// <summary>
    /// Whether the sky's (and the probes') reflections are used. On by default; off, specular indirect light comes from
    /// the hemispheric ambient (the Low quality tier turns it off, <see cref="QualityTier.IblSpecular"/>).
    /// </summary>
    public bool Specular;

    /// <summary>Multiplies the diffuse light from the sky. Defaults to 1.</summary>
    [Range(0)]
    public float Intensity;

    /// <summary>Multiplies the reflections of the sky and the probes. Defaults to 1.</summary>
    [Range(0)]
    public float SpecularIntensity;

    /// <summary>The fewest frames between two sky bakes while the sky keeps changing, 1..600. Defaults to 2.</summary>
    [Range(1, 600)]
    public int MinFramesBetweenBakes;

    /// <summary>
    /// Scale the sky's light so that its light from straight above equals <see cref="Lighting.Ambient"/> (on by
    /// default): the diffuse light per colour channel, so the game keeps the ambient colour and level it chose (and a
    /// <see cref="Yeti.Atmosphere.TimeOfDay"/> profile its night) and gains the sky's directions (darker below, the
    /// horizon's tint at the sides); the reflections by brightness. Mirror-like reflections keep the sky's own
    /// brightness (a lake shows the sky as it is); rougher ones are scaled ((1 - roughness)⁴ of the way back to the sky's
    /// brightness). Off, the sky lights at its own brightness, which for a typical bright sky
    /// is two or three times the default ambient.
    /// </summary>
    public bool MatchAmbient;

    /// <summary>Creates the defaults: on, with reflections, matched to the ambient, intensities 1, a bake at most every 2 frames.</summary>
    public ImageBasedLighting()
    {
        Enabled = true;
        MatchAmbient = true;
        Specular = true;
        Intensity = 1f;
        SpecularIntensity = 1f;
        MinFramesBetweenBakes = 2;
    }
}

/// <summary>
/// A box-shaped reflection probe: put it on an entity with a <c>Transform3D</c>. Baked on demand
/// (<see cref="ReflectionProbes.Bake(Entity)"/>), it captures the scene around its position into an environment map, and
/// <see cref="LightingModel.Pbr"/> surfaces inside its box take their reflections and indirect diffuse light from it,
/// parallax-corrected to the box, fading out over <see cref="BlendDistance"/> at its faces into the sky's light.
/// </summary>
/// <remarks>
/// <para>Each camera uses the <see cref="ReflectionProbes.MaxPerView"/> (4) baked probes nearest to it, smallest box
/// first where they overlap. At most <see cref="ReflectionProbes.MaxProbes"/> probes are baked at once.</para>
/// <para>A probe captures what is static: bake it again after the scene around it changes. Moving it moves its box, not
/// its capture. Create it with <c>new ReflectionProbe()</c> for the defaults; <c>default</c> is disabled.</para>
/// </remarks>
public struct ReflectionProbe : IComponent
{
    /// <summary>Whether the probe lights surfaces (and is baked). The constructor turns it on.</summary>
    public bool Enabled;

    /// <summary>The box's size in meters, centred on the entity (world axes; rotation is ignored). Defaults to 10 × 5 × 10.</summary>
    [Unit(FieldUnit.Meters)]
    public Vector3 Size;

    /// <summary>How far inside the box, in meters, its light fades in from the sky's. Defaults to 1.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float BlendDistance;

    /// <summary>Multiplies the captured light. Defaults to 1.</summary>
    [Range(0)]
    public float Intensity;

    /// <summary>The capture point relative to the entity (inside the box). Defaults to zero, the box's centre.</summary>
    public Vector3 CaptureOffset;

    /// <summary>Creates an enabled 10 × 5 × 10 m probe that blends over 1 m.</summary>
    public ReflectionProbe()
    {
        Enabled = true;
        Size = new Vector3(10f, 5f, 10f);
        BlendDistance = 1f;
        Intensity = 1f;
    }
}

/// <summary>
/// Bakes <see cref="ReflectionProbe"/>s. A resource the client adds. Baking happens on the GPU at the next frames
/// (one probe every two frames: six views of the scene around it, then the filtering), so call it after the scene is
/// built, or from an editor button.
/// </summary>
/// <remarks>
/// Every baked probe keeps one row of the image-based lighting atlas (256 × 128 texels, RGBA16F) until it is removed or
/// <see cref="Clear"/> is called. Probes light <see cref="LightingModel.Pbr"/> surfaces only, and only while
/// <see cref="ImageBasedLighting.Enabled"/> and the quality tier allow them (<see cref="QualityTier.ReflectionProbes"/>).
/// </remarks>
public sealed class ReflectionProbes
{
    /// <summary>The most probes affecting one camera (compiled into the lit shaders): 4.</summary>
    public const int MaxPerView = 4;

    private readonly List<int> _queue = [];
    private bool _all;

    /// <summary>The most probes baked at once (atlas rows), 1..32. Defaults to 8. Set it before the first bake.</summary>
    public int MaxProbes
    {
        get;
        set => field = Math.Clamp(value, 1, 32);
    } = 8;

    /// <summary>The size in pixels of each of a probe's six capture views, 32..512. Defaults to 128.</summary>
    public int CaptureResolution
    {
        get;
        set => field = Math.Clamp(value, 32, 512);
    } = 128;

    /// <summary>The capture views' near plane in meters. Defaults to 0.1.</summary>
    public float CaptureNear { get; set; } = 0.1f;

    /// <summary>The capture views' far plane in meters. Defaults to 500.</summary>
    public float CaptureFar { get; set; } = 500f;

    /// <summary>The layers the capture views draw (a <see cref="Camera3D.LayerMask"/>). Defaults to all.</summary>
    public uint LayerMask { get; set; } = uint.MaxValue;

    /// <summary>Whether baked probes light surfaces. On by default (a quality tier can still turn them off).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Queues <paramref name="probe"/>'s entity for baking at the next frames (again if it was baked).</summary>
    public void Bake(Entity probe)
    {
        if (!_queue.Contains(probe.Id)) _queue.Add(probe.Id);
    }

    /// <summary>Queues every enabled probe in the world for baking.</summary>
    public void BakeAll() => _all = true;

    /// <summary>Forgets every baked probe (they light nothing until baked again).</summary>
    public void Clear() => ClearRequested = true;

    /// <summary>How many probes are baked and resident.</summary>
    public int BakedCount => Baked.Count;

    /// <summary>Whether <paramref name="probe"/> is baked.</summary>
    public bool IsBaked(Entity probe) => Baked.ContainsKey(probe.Id);

    /// <summary>Whether a bake is queued or running.</summary>
    public bool Baking => _all || _queue.Count > 0 || Running >= 0;

    /// <summary>Baked probes: entity id to atlas row (1..<see cref="MaxProbes"/>).</summary>
    internal Dictionary<int, int> Baked { get; } = [];

    /// <summary>The entity id being baked, or -1.</summary>
    internal int Running { get; set; } = -1;

    /// <summary>Set by <see cref="Clear"/>; the renderer frees the rows.</summary>
    internal bool ClearRequested { get; set; }

    /// <summary>Takes the "bake every probe" request.</summary>
    internal bool TakeAll()
    {
        var all = _all;
        _all = false;
        return all;
    }

    /// <summary>The next queued entity id, or -1.</summary>
    internal int Dequeue()
    {
        if (_queue.Count == 0) return -1;
        var id = _queue[0];
        _queue.RemoveAt(0);
        return id;
    }

    /// <summary>Queues an entity id (renderer side).</summary>
    internal void Enqueue(int id)
    {
        if (!_queue.Contains(id)) _queue.Add(id);
    }
}

/// <summary>
/// The C# mirror of yeti_brdf.glsl: the same formulas, for tests and CPU-side checks.
/// </summary>
internal static class BrdfMath
{
    /// <summary>GGX normal distribution, <c>a</c> = roughness².</summary>
    public static float DGgx(float nh, float a)
    {
        var a2 = a * a;
        var d = nh * nh * (a2 - 1f) + 1f;
        return a2 / (MathF.PI * d * d);
    }

    /// <summary>Height-correlated Smith-GGX visibility, V = G / (4 nl nv).</summary>
    public static float VSmithGgxCorrelated(float nv, float nl, float a)
    {
        var a2 = a * a;
        var lv = nl * MathF.Sqrt(nv * nv * (1f - a2) + a2);
        var ll = nv * MathF.Sqrt(nl * nl * (1f - a2) + a2);
        return 0.5f / MathF.Max(lv + ll, 1e-5f);
    }

    /// <summary>Schlick's Fresnel.</summary>
    public static Vector3 FSchlick(Vector3 f0, float vh)
    {
        var f = MathF.Pow(1f - Math.Clamp(vh, 0f, 1f), 5f);
        return f0 + (Vector3.One - f0) * f;
    }

    /// <summary>A unit direction to the octahedral 0..1 square (+Y at the centre).</summary>
    public static Vector2 OctEncode(Vector3 d)
    {
        d /= MathF.Max(MathF.Abs(d.X) + MathF.Abs(d.Y) + MathF.Abs(d.Z), 1e-8f);
        var p = new Vector2(d.X, d.Z);
        if (d.Y < 0f) p = new Vector2((1f - MathF.Abs(p.Y)) * SignNotZero(p.X), (1f - MathF.Abs(p.X)) * SignNotZero(p.Y));
        return p * 0.5f + new Vector2(0.5f);
    }

    /// <summary>The octahedral square back to a unit direction.</summary>
    public static Vector3 OctDecode(Vector2 uv)
    {
        var p = uv * 2f - Vector2.One;
        var d = new Vector3(p.X, 1f - MathF.Abs(p.X) - MathF.Abs(p.Y), p.Y);
        if (d.Y < 0f) d = new Vector3((1f - MathF.Abs(d.Z)) * SignNotZero(d.X), d.Y, (1f - MathF.Abs(d.X)) * SignNotZero(d.Z));
        return Vector3.Normalize(d);
    }

    /// <summary>
    /// The directional albedo of the specular lobe (∫ f·cosθ over the hemisphere, for f0 = 1) at <paramref name="nv"/>
    /// and perceptual roughness <paramref name="roughness"/>, by brute force over <paramref name="steps"/>² directions:
    /// the energy test's reference (it must stay at or below 1).
    /// </summary>
    public static float SpecularAlbedo(float nv, float roughness, int steps = 256)
    {
        var a = roughness * roughness;
        var v = new Vector3(MathF.Sqrt(1f - nv * nv), 0f, nv);
        var sum = 0.0;
        for (var i = 0; i < steps; i++)
        {
            var cosTheta = (i + 0.5f) / steps; // uniform in cos θ: dω = dcosθ dφ
            var sinTheta = MathF.Sqrt(1f - cosTheta * cosTheta);
            for (var j = 0; j < steps; j++)
            {
                var phi = (j + 0.5f) / steps * 2f * MathF.PI;
                var l = new Vector3(sinTheta * MathF.Cos(phi), sinTheta * MathF.Sin(phi), cosTheta);
                var h = Vector3.Normalize(l + v);
                var f = DGgx(h.Z, a) * VSmithGgxCorrelated(nv, l.Z, a); // f0 = 1: Fresnel is 1
                sum += f * l.Z * (1.0 / steps) * (2.0 * Math.PI / steps);
            }
        }
        return (float)sum;
    }

    private static float SignNotZero(float v) => v >= 0f ? 1f : -1f;
}

/// <summary>
/// The image-based lighting atlas's layout, mirrored by yeti_lighting.glsl's <c>yetiIblTile</c>: one 256 ×
/// 128 row per environment (row 0 the sky, then the probes), each with the specular levels (128, 64, 32, 16 and 8 px
/// octahedral tiles for roughness 0, 0.25, 0.5, 0.75 and 1), the irradiance (32 px), and in row 0 the BRDF lookup
/// table (64 px).
/// </summary>
internal static class IblAtlas
{
    /// <summary>A row's width and height in texels.</summary>
    public const int RowWidth = 256, RowHeight = 128;

    /// <summary>The specular levels.</summary>
    public const int Levels = 5;

    /// <summary>The size of the environment captures (level 0's size).</summary>
    public const int EnvironmentSize = 128;

    /// <summary>The irradiance tile's and the lookup table's sizes.</summary>
    public const int IrradianceSize = 32, LutSize = 64;

    /// <summary>Specular level <paramref name="level"/>'s tile in row <paramref name="row"/> (texels, y = memory rows).</summary>
    public static Backend.RectI Level(int row, int level)
    {
        var y = row * RowHeight;
        return level switch
        {
            <= 0 => new(0, y, 128, 128),
            1 => new(128, y, 64, 64),
            2 => new(192, y, 32, 32),
            3 => new(224, y, 16, 16),
            _ => new(240, y, 8, 8),
        };
    }

    /// <summary>Row <paramref name="row"/>'s irradiance tile.</summary>
    public static Backend.RectI Irradiance(int row) => new(128, row * RowHeight + 64, IrradianceSize, IrradianceSize);

    /// <summary>The BRDF lookup table's tile (row 0).</summary>
    public static Backend.RectI Lut => new(192, 64, LutSize, LutSize);

    /// <summary>The perceptual roughness of a specular level.</summary>
    public static float Roughness(int level) => level / (float)(Levels - 1);
}
