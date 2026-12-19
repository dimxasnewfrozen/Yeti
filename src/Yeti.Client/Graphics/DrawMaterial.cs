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

    /// <summary>A model's material.</summary>
    public DrawMaterial(in MaterialData material) => Maps = material.Maps;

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
        return material;
    }

    /// <summary>The albedo colour (map 0): the <c>colDiffuse</c> a mesh draw sets.</summary>
    public readonly Color AlbedoColor => Maps[Albedo].Color;

    /// <summary>Whether map <paramref name="map"/> is one of raylib's cubemap maps (never bound as a 2D texture).</summary>
    public static bool IsCubemap(int map) => map is Cubemap or Irradiance or Prefilter;
}
