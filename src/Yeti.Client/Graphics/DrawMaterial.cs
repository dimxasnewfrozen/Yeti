using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The material of one mesh draw (M19 S11, replacing raylib's <c>Material</c>): its twelve maps (texture on the device,
/// colour, value), map <c>i</c> bound to texture unit <c>i</c> as raylib's <c>DrawMesh</c> bound them. A value: draw
/// paths copy a model's material, change the albedo colour or put <see cref="MaterialUniforms"/> textures in maps 1..4,
/// and draw, without touching the model.
/// </summary>
internal struct DrawMaterial
{
    /// <summary>raylib's map indices that matter to Yeti.</summary>
    public const int Albedo = 0, Specular = 1, Cubemap = 7, Irradiance = 8, Prefilter = 9;

    /// <summary>The maps.</summary>
    public MaterialMaps Maps;

    /// <summary>The PBR factors (M22 S2): a model material's, or <see cref="PbrFactors.Default"/>.</summary>
    public PbrFactors Pbr;

    /// <summary>A model's material.</summary>
    public DrawMaterial(in MaterialData material)
    {
        Maps = material.Maps;
        Pbr = material.Pbr.OrDefault;
    }

    /// <summary>
    /// raylib's <c>LoadMaterialDefault</c>: the albedo map is <paramref name="white"/> (the device's white texture),
    /// tinted white; the specular colour is white too.
    /// </summary>
    public static DrawMaterial Default(GpuTexture white)
    {
        var material = default(DrawMaterial);
        material.Maps[Albedo].Texture = white;
        material.Maps[Albedo].Color = Color.White;
        material.Maps[Specular].Color = Color.White;
        material.Pbr = PbrFactors.Default;
        return material;
    }

    /// <summary>The albedo colour (map 0): the <c>colDiffuse</c> a mesh draw sets.</summary>
    public readonly Color AlbedoColor => Maps[Albedo].Color;

    /// <summary>Whether map <paramref name="map"/> is one of raylib's cubemap maps (never bound as a 2D texture).</summary>
    public static bool IsCubemap(int map) => map is Cubemap or Irradiance or Prefilter;
}

/// <summary>
/// The PBR inputs of one lit draw (M22 S2): lit.frag's <c>yetiPbr</c> (metallic, roughness, normal scale, occlusion
/// strength), <c>yetiEmission</c> (linear emitted colour) and <c>yetiPbrMaps</c> (bit <c>i</c> set when material map
/// <c>i</c>, 1..5, holds a texture to use), and <c>yetiTranslucency</c> (M24 A1).
/// </summary>
/// <param name="Factors">Metallic, roughness, normal scale, occlusion strength.</param>
/// <param name="Emission">The emitted colour, linear (w unused).</param>
/// <param name="Maps">The map bits.</param>
/// <param name="Translucency">
/// The light the surface lets through (M24 A1, yeti_lighting.glsl's <c>yetiShadePbrFoliage</c>): rgb the linear tint
/// times the strength (zero: opaque), w the thickness 0..1.
/// </param>
internal readonly record struct PbrSurface(Vector4 Factors, Vector4 Emission, int Maps, Vector4 Translucency = default)
{
    // The map bits mirror lit.frag's yetiPbrMaps: bit i is material map i, so metalness 1 << 1, normal 1 << 2,
    // roughness 1 << 3, occlusion 1 << 4, emission 1 << 5. Only the bits C# reads are named here.

    /// <summary>The normal-map bit (map 2).</summary>
    public const int NormalBit = 1 << 2;

    /// <summary>The emission-map bit (map 5), cleared when the material emits nothing.</summary>
    public const int EmissionBit = 1 << 5;

    /// <summary>A surface without PBR inputs: <see cref="PbrFactors.Default"/>, no maps.</summary>
    public static PbrSurface Default { get; } = Of(PbrFactors.Default, 0);

    /// <summary>The inputs of <paramref name="factors"/> with the map bits <paramref name="maps"/>.</summary>
    public static PbrSurface Of(in PbrFactors factors, int maps) => new(
        new Vector4(factors.Metallic, factors.Roughness, factors.NormalScale, factors.OcclusionStrength),
        new Vector4(factors.Emissive, 0f), maps);

    /// <summary>A <see cref="Material"/>'s inputs, with the map bits of the textures its draw bound.</summary>
    public static PbrSurface Of(in Material m, int maps)
    {
        var emissive = m.EmissiveColor.R + m.EmissiveColor.G + m.EmissiveColor.B == 0 ? Vector3.Zero
            : ToLinear(m.EmissiveColor) * (float.IsFinite(m.EmissiveIntensity) ? MathF.Max(0f, m.EmissiveIntensity) : 1f);
        if (emissive == Vector3.Zero) maps &= ~EmissionBit;
        return new(new Vector4(m.Metallic, m.Roughness, m.NormalScale, m.OcclusionStrength), new Vector4(emissive, 0f), maps, TranslucencyOf(m));
    }

    /// <summary>
    /// <paramref name="m"/>'s translucency as lit.frag reads it: the linear <see cref="Material.TranslucencyColor"/> times
    /// <see cref="Material.Translucency"/> (clamped to 0..<see cref="Material.MaxTranslucency"/>, zero when not finite),
    /// and <see cref="Material.Thickness"/> clamped to 0..1 in w. Zero for an opaque material.
    /// </summary>
    public static Vector4 TranslucencyOf(in Material m)
    {
        var strength = float.IsFinite(m.Translucency) ? Math.Clamp(m.Translucency, 0f, Material.MaxTranslucency) : 0f;
        if (strength <= 0f) return Vector4.Zero;
        var thickness = float.IsFinite(m.Thickness) ? Math.Clamp(m.Thickness, 0f, 1f) : 0f;
        return new Vector4(ToLinear(m.TranslucencyColor) * strength, thickness);
    }

    /// <summary>A model material's inputs: its factors, and the bits of maps 1..5 that hold a texture other than <paramref name="white"/>.</summary>
    public static PbrSurface Of(in DrawMaterial material, GpuTexture white)
    {
        var maps = 0;
        for (var i = 1; i <= 5; i++)
        {
            var t = material.Maps[i].Texture;
            if (!t.IsNull && t != white) maps |= 1 << i;
        }
        return Of(material.Pbr, maps);
    }

    /// <summary>An 8-bit display colour in linear light (yeti_brdf.glsl's <c>yetiToLinear</c>).</summary>
    public static Vector3 ToLinear(Color c) =>
        new(MathF.Pow(c.R / 255f, 2.2f), MathF.Pow(c.G / 255f, 2.2f), MathF.Pow(c.B / 255f, 2.2f));
}
