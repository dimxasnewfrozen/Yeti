using System.Numerics;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M24 A3 (D-078): hierarchical wind. The world <see cref="Wind"/> resource and <see cref="WindResponse"/> defaults (off
/// for ordinary surfaces), what the draw record carries (<see cref="WindMath"/>), the C# twin of yeti_wind.glsl (trunk,
/// branch, flutter, travelling gusts) and the batching and shader wiring.
/// </summary>
public class WindTests
{
    private static readonly Wind Default = new();

    private static (Vector4 Wind, Vector4 Gust, Vector4 Wave) Frame(float time, float step = 0f) => WindMath.Frame(Default, time, step);

    [Fact]
    public void The_world_wind_has_its_documented_defaults_and_rejects_bad_values()
    {
        var w = new Wind();
        Assert.Equal(new Vector2(1f, 0.35f), w.Direction);
        Assert.Equal(1f, w.Strength);
        Assert.Equal(0.6f, w.GustStrength);
        Assert.Equal(40f, w.GustScale);
        Assert.Equal(8f, w.GustSpeed);
        Assert.Equal(0.25f, w.TrunkFrequency);
        Assert.Equal(0.9f, w.BranchFrequency);
        Assert.Equal(4f, w.FlutterFrequency);
        Assert.Equal(8f, w.DefaultHeight);
        w.Strength = 0f;
        w.GustStrength = 0f;
        Assert.Throws<ArgumentOutOfRangeException>(() => w.Strength = -1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => w.Strength = float.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => w.GustStrength = -0.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => w.GustScale = 0f);
        Assert.Throws<ArgumentOutOfRangeException>(() => w.DefaultHeight = -2f);
    }

    [Fact]
    public void Surfaces_dont_move_unless_they_opt_in()
    {
        Assert.False(default(WindResponse).IsEnabled);
        Assert.False(new Material().Wind.IsEnabled);
        Assert.False(new ModelRenderer().Wind.IsEnabled);
        Assert.False(new FoliagePrototype().Wind.IsEnabled);
        Assert.Equal(Vector4.Zero, WindMath.Pack(default, 5f, 8f));
        Assert.Equal(Vector4.Zero, new MeshDraw().WindResponse);
        Assert.True(new WindResponse(0.2f).IsEnabled);
        Assert.True(new WindResponse(0f, 0f, 0.02f).IsEnabled);
    }

    [Fact]
    public void The_response_is_packed_with_its_height_its_weights_and_clamped_amounts()
    {
        Assert.Equal(new Vector4(0.2f, 0.1f, 0.03f, 12f), WindMath.Pack(new WindResponse(0.2f, 0.1f, 0.03f) { Height = 12f }, 5f, 8f));
        Assert.Equal(5f, WindMath.Pack(new WindResponse(0.2f), 5f, 8f).W); // the bounds
        Assert.Equal(8f, WindMath.Pack(new WindResponse(0.2f), 0f, 8f).W); // Wind.DefaultHeight
        Assert.Equal(-5f, WindMath.Pack(new WindResponse(0.2f) { VertexColors = true }, 5f, 8f).W); // negative: vertex-colour weights
        var clamped = WindMath.Pack(new WindResponse(100f, float.NaN, -1f), 5f, 8f);
        Assert.Equal(WindMath.MaxAmount, clamped.X);
        Assert.Equal(0f, clamped.Y);
        Assert.Equal(0f, clamped.Z);
        Assert.Equal(7f, WindMath.BoundsHeight(new BoundingSphere(new Vector3(0f, 4f, 0f), 3f)));
    }

    [Fact]
    public void The_frame_normalizes_the_direction_and_keeps_a_short_step_for_the_motion_vectors()
    {
        var (wind, gust, wave) = WindMath.Frame(new Wind { Direction = new Vector2(3f, 4f), GustScale = 20f }, 12f, 1f / 60f);
        Assert.Equal(0.6f, wind.X, 5);
        Assert.Equal(0.8f, wind.Y, 5);
        Assert.Equal(1f, wind.Z);
        Assert.Equal(12f, wind.W);
        Assert.Equal(0.05f, gust.Y, 5);
        Assert.Equal(1f / 60f, gust.W, 5);
        Assert.Equal(0.25f * MathF.Tau, wave.X, 5);
        Assert.Equal(0f, WindMath.Frame(Default, 12f, 0.5f).Gust.W); // a jump in time: no wind motion
        Assert.Equal(0f, WindMath.Frame(Default, 12f, -0.1f).Gust.W);
        var still = WindMath.Frame(new Wind { Direction = Vector2.Zero }, 12f, 0f);
        Assert.Equal(0f, still.Wind.Z);
        Assert.Equal(0f, still.Gust.X);
    }

    [Fact]
    public void The_trunk_sways_from_its_base_along_the_wind_and_the_base_stays_put()
    {
        var (wind, gust, wave) = Frame(3.7f);
        var response = WindMath.Pack(new WindResponse(0.3f), 10f, 8f);
        var pivot = new Vector3(4f, 0f, -9f);
        Assert.Equal(Vector3.Zero, WindMath.Offset(Vector3.Zero, Vector4.One, pivot, wind, gust, wave, response, 3.7f));
        var top = WindMath.Offset(new Vector3(0f, 10f, 0f), Vector4.One, pivot, wind, gust, wave, response, 3.7f);
        var middle = WindMath.Offset(new Vector3(0f, 5f, 0f), Vector4.One, pivot, wind, gust, wave, response, 3.7f);
        var along = Vector2.Dot(new Vector2(top.X, top.Z), new Vector2(wind.X, wind.Y));
        Assert.InRange(along, 0.3f * 0.2f * 0.9f, 0.3f * 1.6f * 1.05f); // leaning with the wind, at most strength + gust
        Assert.True(top.Y <= 0f); // it sinks a little to keep its length
        Assert.InRange(new Vector2(middle.X, middle.Z).Length(), 0f, new Vector2(top.X, top.Z).Length() * 0.3f); // the square of the height
    }

    [Fact]
    public void Painted_vertex_colours_weight_the_trunk_branches_and_leaves()
    {
        var (wind, gust, wave) = Frame(1.3f);
        var response = WindMath.Pack(new WindResponse(0.3f, 0.1f, 0.05f) { VertexColors = true }, 10f, 8f);
        var p = new Vector3(0.5f, 8f, 0.2f);
        // R flutter, G phase, B stiffness, A trunk: all off, nothing moves whatever the height.
        Assert.Equal(Vector3.Zero, WindMath.Offset(p, new Vector4(0f, 0.3f, 1f, 0f), Vector3.Zero, wind, gust, wave, response, 1.3f));
        var trunkOnly = WindMath.Offset(p, new Vector4(0f, 0.3f, 1f, 1f), Vector3.Zero, wind, gust, wave, response, 1.3f);
        Assert.NotEqual(0f, trunkOnly.X);
        var leafOnly = WindMath.Offset(p, new Vector4(1f, 0.3f, 1f, 0f), Vector3.Zero, wind, gust, wave, response, 1.3f);
        Assert.NotEqual(0f, leafOnly.Y);
        Assert.Equal(leafOnly.X, leafOnly.Z / wind.Y * wind.X, 3); // flutter rides along the wind and up
    }

    [Fact]
    public void Leaves_flutter_faster_than_branches_bend()
    {
        var response = WindMath.Pack(new WindResponse(0f, 0.1f, 0.05f), 2f, 8f);
        var steady = new Wind { GustStrength = 0f };
        float Change(Vector4 color)
        {
            var total = 0f;
            var previous = Vector3.Zero;
            for (var i = 0; i <= 120; i++)
            {
                var t = i / 60f;
                var (wind, gust, wave) = WindMath.Frame(steady, t, 0f);
                var o = WindMath.Offset(new Vector3(0f, 2f, 0f), color, Vector3.Zero, wind, gust, wave, response with { W = -2f }, t);
                if (i > 0) total += (o - previous).Length();
                previous = o;
            }
            return total;
        }
        var branch = Change(new Vector4(0f, 0.2f, 0f, 0f));
        var leaf = Change(new Vector4(1f, 0.2f, 1f, 0f));
        Assert.True(leaf > branch, $"leaf {leaf} vs branch {branch}");
    }

    [Fact]
    public void Gusts_are_patches_that_travel_along_the_wind()
    {
        var (wind, gust, _) = Frame(0f);
        var seen = new HashSet<int>();
        for (var x = 0; x < 400; x += 7)
        {
            var g = WindMath.Gust(new Vector2(x, 13f), wind, gust, 5f);
            Assert.InRange(g, 0f, 1f);
            seen.Add((int)(g * 4.99f));
        }
        Assert.True(seen.Count >= 3, "gusts vary across the world");
        // Ten seconds later, the same gust is GustSpeed * 10 m further downwind.
        var here = new Vector2(31f, -7f);
        var downwind = here + new Vector2(wind.X, wind.Y) * (Default.GustSpeed * 10f);
        Assert.Equal(WindMath.Gust(here, wind, gust, 2f), WindMath.Gust(downwind, wind, gust, 12f), 3);
    }

    [Fact]
    public void The_noise_hash_is_the_shaders_integer_hash()
    {
        // yeti_wind.glsl: h = (x * 0x8da6b343) ^ (y * 0xd8163841); h = (h ^ (h >> 15)) * 0x2c1b3c6d; h ^= h >> 12; (h & 0xffff) / 65535.
        uint x = 3u, y = 5u;
        var h = unchecked((x * 0x8da6b343u) ^ (y * 0xd8163841u));
        h = unchecked((h ^ (h >> 15)) * 0x2c1b3c6du);
        h ^= h >> 12;
        Assert.Equal((h & 0xffffu) / 65535f, WindMath.Hash(3, 5));
        Assert.Equal(WindMath.Hash(0, 0), WindMath.Noise(Vector2.Zero));
        Assert.InRange(WindMath.Noise(new Vector2(12.3f, -4.5f)), 0f, 1f);
    }

    [Fact]
    public void A_still_world_or_a_surface_without_a_response_doesnt_move()
    {
        var calm = WindMath.Frame(new Wind { Strength = 0f, GustStrength = 0f }, 3f, 0f);
        var response = WindMath.Pack(new WindResponse(0.3f, 0.1f, 0.05f), 10f, 8f);
        Assert.Equal(Vector3.Zero, WindMath.Offset(new Vector3(0f, 9f, 0f), Vector4.One, Vector3.Zero, calm.Wind, calm.Gust, calm.Wave, response, 3f));
        var (wind, gust, wave) = Frame(3f);
        Assert.Equal(Vector3.Zero, WindMath.Offset(new Vector3(0f, 9f, 0f), Vector4.One, Vector3.Zero, wind, gust, wave, Vector4.Zero, 3f));
    }

    [Fact]
    public void Mesh_draws_take_a_response_and_give_it_back()
    {
        var draws = new MeshDraw();
        Assert.False(draws.BeginWind(default, 5f));
        Assert.Equal(Vector4.Zero, draws.WindResponse);
        Assert.True(draws.BeginWind(new WindResponse(0.2f), 5f));
        Assert.Equal(new Vector4(0.2f, 0f, 0f, 5f), draws.WindResponse);
        draws.WindDefaultHeight = 3f;
        Assert.True(draws.BeginWind(new WindResponse(0.2f), 0f));
        Assert.Equal(3f, draws.WindResponse.W);
    }

    [Fact]
    public void Renderers_with_different_wind_dont_share_an_instanced_draw()
    {
        var a = new MeshRendererKind.Item { Mesh = 1, Material = new Material() };
        var b = a;
        Assert.True(MeshRendererKind.SameBatch(a, b, false));
        b.Material.Wind = new WindResponse(0.2f);
        Assert.False(MeshRendererKind.SameBatch(a, b, false));
        Assert.False(MeshRendererKind.SameBatch(a, b, true)); // the shadow pass moves too
        a.Material.Wind = new WindResponse(0.2f);
        Assert.True(MeshRendererKind.SameBatch(a, b, true));
        Assert.True(WindMath.Same(default, new WindResponse { Height = 4f })); // both off
    }

    [Fact]
    public void The_draw_record_and_the_shaders_carry_the_wind()
    {
        foreach (var name in new[] { "yetiWind", "yetiWindGust", "yetiWindWave", "yetiWindResponse" })
        {
            Assert.True(LitInterface2.DrawLayout.IndexOf(name) >= 0, name);
            Assert.True(LitInterface2.FoliageDrawLayout.IndexOf(name) >= 0, name); // the foliage record extends the mesh record
            Assert.DoesNotContain(name, LitInterface2.SurfaceFromBlock); // MeshDraw writes them per draw
        }
        var include = LitShader.ReadResourceRaw("yeti_wind.glsl");
        Assert.Contains("vec3 yetiWindOffset(vec3 ywPosition, vec4 ywColor, vec3 ywPivot, float ywTime)", include);
        foreach (var file in new[] { "lit.vert", "shadow.vert", "foliage.vert" })
        {
            var source = LitShader.ReadResourceRaw(file);
            Assert.Contains("#include \"yeti_wind.glsl\"", source);
            Assert.Contains("yetiWindOffset(", source);
        }
        // A user shader's record members are macros ("uniform float time" becomes "#define time ..."): every name the include
        // declares is yeti- or yw-prefixed, so none can be rewritten (a plain "time" parameter broke a toon shader's v2 twin).
        var code = System.Text.RegularExpressions.Regex.Replace(include, @"//[^\n]*", "");
        var declared = System.Text.RegularExpressions.Regex.Matches(code, @"\b(?:float|int|uint|bool|vec[234]|ivec[234])\s+([A-Za-z_]\w*)");
        Assert.NotEmpty(declared);
        foreach (System.Text.RegularExpressions.Match m in declared)
        {
            var name = m.Groups[1].Value;
            Assert.True(name.StartsWith("yw", StringComparison.Ordinal) || name.StartsWith("yeti", StringComparison.Ordinal), name);
        }
        // Last frame's wind goes into the motion vectors.
        Assert.Contains("yetiWind.w - yetiWindGust.w", LitShader.ReadResourceRaw("lit.vert"));
        Assert.Contains("yetiWind.w - yetiWindGust.w", LitShader.ReadResourceRaw("foliage.vert"));
    }
}
