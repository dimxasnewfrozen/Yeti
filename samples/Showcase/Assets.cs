using System.Numerics;
using Yeti;
using Yeti.Graphics;

namespace Showcase;

/// <summary>
/// The showcase's CC0 assets (CREDITS.md, D-076 D5), loaded once at startup: ambientCG texture sets for the ground, the
/// huts, the doors and the bark, and Poly Haven models for the campfire, the lanterns, the rocks and the barrels. In a
/// published build the textures arrive BC-compressed (KTX2, the M21 import pipeline), the models' own textures as they are.
/// </summary>
internal sealed class ShowcaseAssets
{
    /// <summary>Colour, normal and packed AO/roughness maps (glTF's packing: occlusion in red, roughness in green).</summary>
    public readonly record struct Set(Texture Color, Texture Normal, Texture Arm);

    public Set Bricks, Planks, Roof, Bark;
    public Model FirePit, Lantern, Rock, Barrel;


    public static ShowcaseAssets Load(App app)
    {
        var textures = app.Resources.Get<Textures>();
        var models = app.Resources.Get<Models>();
        textures.DefaultFilter = TextureFilter.Trilinear; // tiled photo textures: mipmapped, so they stay calm in the distance (the default is pixel art's Point)
        Set Load(string name) =>
            new(textures.Load($"textures/{name}_color.png"), textures.Load($"textures/{name}_normal.png"), textures.Load($"textures/{name}_arm.png"));
        return new ShowcaseAssets
        {
            Bricks = Load("bricks"),
            Planks = Load("planks"),
            Roof = Load("roof"),
            Bark = Load("bark"),
            FirePit = models.Load("models/stone_fire_pit/stone_fire_pit.gltf"),
            Lantern = models.Load("models/wooden_lantern_01/wooden_lantern_01.gltf"),
            Rock = models.Load("models/rock_07/rock_07.gltf"),
            Barrel = models.Load("models/barrel_03/barrel_03.gltf"),
        };
    }

    /// <summary>A PBR material from a texture set, tinted by <paramref name="tint"/>.</summary>
    public static Material Material(Set set, Color tint, float roughness = 1f) => new(tint, set.Color)
    {
        NormalMap = set.Normal,
        MetallicRoughnessMap = set.Arm,
        OcclusionMap = set.Arm,
        Roughness = roughness,
    };

    /// <summary>
    /// A box mesh whose UVs repeat every <paramref name="metersPerRepeat"/> meters on each face (so a brick or plank
    /// texture keeps its real size on a wall of any size), centred on the origin.
    /// </summary>
    public static Mesh Box(Meshes meshes, Vector3 size, float metersPerRepeat)
    {
        var positions = new Vector3[24];
        var normals = new Vector3[24];
        var uvs = new Vector2[24];
        var indices = new int[36];
        ReadOnlySpan<Vector3> axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        var half = size * 0.5f;
        for (var f = 0; f < 6; f++)
        {
            var n = axes[f];
            // u along a horizontal edge of the face, v up it (or along Z on the top and bottom faces).
            var u = MathF.Abs(n.Y) > 0.5f ? Vector3.UnitX : Vector3.Cross(Vector3.UnitY, n);
            var v = MathF.Abs(n.Y) > 0.5f ? Vector3.Cross(n, u) : Vector3.UnitY;
            for (var k = 0; k < 4; k++)
            {
                var su = k is 1 or 2 ? 1f : -1f;
                var sv = k >= 2 ? 1f : -1f;
                var p = n * Dot(half, n) + u * su * Dot(half, u) + v * sv * Dot(half, v);
                positions[f * 4 + k] = p;
                normals[f * 4 + k] = n;
                uvs[f * 4 + k] = new Vector2(Vector3.Dot(p, u), -Vector3.Dot(p, v)) / metersPerRepeat;
            }
            int b = f * 4, i = f * 6;
            // Counter-clockwise seen from outside: (u, v) is right-handed with the normal pointing at the viewer.
            indices[i] = b;
            indices[i + 1] = b + 1;
            indices[i + 2] = b + 2;
            indices[i + 3] = b;
            indices[i + 4] = b + 2;
            indices[i + 5] = b + 3;
        }
        return meshes.Create(positions, normals, uvs, indices);
    }

    private static float Dot(Vector3 half, Vector3 axis) => MathF.Abs(Vector3.Dot(half, axis));
}
