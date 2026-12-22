using System.Numerics;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M24 A1 (D-078): foliage shading. The material's translucency and thickness, the foliage prototype's blade width and
/// root occlusion, <see cref="FoliageSettings.MinBladePixels"/> and <see cref="Lighting.AntiAliasCutouts"/>: their
/// documented defaults (which change nothing on existing materials), what the lit shader receives, and the v2 records and
/// shaders that carry them.
/// </summary>
public class FoliageShadingTests
{
    [Fact]
    public void Materials_are_opaque_by_default_and_their_surface_carries_no_translucency()
    {
        var m = new Material();
        Assert.Equal(0f, m.Translucency);
        Assert.Equal(Color.White, m.TranslucencyColor);
        Assert.Equal(0f, m.Thickness);
        Assert.Equal(Vector4.Zero, PbrSurface.Of(m, 0).Translucency);
        Assert.Equal(Vector4.Zero, PbrSurface.Of(default(Material), 0).Translucency);
        Assert.Equal(Vector4.Zero, PbrSurface.Default.Translucency);
    }

    [Fact]
    public void Translucency_reaches_the_shader_as_the_linear_tint_times_the_strength_and_the_thickness()
    {
        var m = new Material { Translucency = 0.5f, TranslucencyColor = new Color(255, 128, 0), Thickness = 0.25f };
        var t = PbrSurface.Of(m, 0).Translucency;
        Assert.Equal(0.5f, t.X, 4);
        Assert.Equal(MathF.Pow(128f / 255f, 2.2f) * 0.5f, t.Y, 4);
        Assert.Equal(0f, t.Z);
        Assert.Equal(0.25f, t.W);
    }

    [Theory]
    [InlineData(-1f, 0.5f, 0f)]
    [InlineData(float.NaN, 0.5f, 0f)]
    [InlineData(float.PositiveInfinity, 0.5f, 0f)]
    [InlineData(10f, 0.5f, Material.MaxTranslucency)]
    public void Translucency_is_clamped_and_ignores_values_that_are_not_finite(float strength, float thickness, float expected)
    {
        var t = PbrSurface.TranslucencyOf(new Material { Translucency = strength, Thickness = thickness });
        Assert.Equal(expected, t.X);
        if (expected > 0f) Assert.Equal(thickness, t.W);
    }

    [Theory]
    [InlineData(-1f, 0f)]
    [InlineData(2f, 1f)]
    [InlineData(float.NaN, 0f)]
    public void Thickness_is_clamped_to_0_to_1(float thickness, float expected) =>
        Assert.Equal(expected, PbrSurface.TranslucencyOf(new Material { Translucency = 1f, Thickness = thickness }).W);

    [Fact]
    public void Materials_differing_only_in_translucency_dont_share_an_instanced_draw()
    {
        var a = new Material();
        Assert.True(a.SamePbr(new Material()));
        Assert.False(a.SamePbr(new Material { Translucency = 0.5f }));
        Assert.False(a.SamePbr(new Material { TranslucencyColor = Color.Red }));
        Assert.False(a.SamePbr(new Material { Thickness = 0.5f }));
    }

    [Fact]
    public void Foliage_antialiasing_has_its_documented_defaults()
    {
        var prototype = new FoliagePrototype();
        Assert.Equal(0f, prototype.BladeWidth);
        Assert.Equal(0f, prototype.RootOcclusion);
        var settings = new FoliageSettings();
        Assert.Equal(1f, settings.MinBladePixels);
        settings.MinBladePixels = 0f;
        settings.MinBladePixels = 8f;
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.MinBladePixels = -0.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.MinBladePixels = 8.5f);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.MinBladePixels = float.NaN);
        Assert.True(new Lighting().AntiAliasCutouts);
        Assert.True(new MeshDraw().AntiAliasCutouts);
        Assert.Equal(MeshDraw.CoverageAlphaTest, new MeshDraw().CoverageMode);
    }

    [Fact]
    public void The_v2_records_carry_the_translucency_the_coverage_mode_and_the_blade()
    {
        var draw = LitInterface2.DrawLayout;
        Assert.True(draw.IndexOf("yetiTranslucency") >= 0);
        Assert.True(draw.IndexOf("yetiCoverage") >= 0);
        Assert.Contains("yetiTranslucency", LitInterface2.SurfaceFromBlock); // copied from the v1 block LitShader.SetPbr writes
        Assert.DoesNotContain("yetiCoverage", LitInterface2.SurfaceFromBlock); // MeshDraw writes it per camera
        Assert.True(LitInterface2.FoliageDrawLayout.IndexOf("foliageBlade") >= 0);
        Assert.Contains(LitInterface2.FoliageDrawLayout.IndexOf("foliageBlade"), LitInterface2.Foliage.FromBlock);
        Assert.Contains(LitInterface2.FoliageDefine, LitInterface2.Foliage.Glsl); // lit.frag shades the foliage programs as foliage
        Assert.DoesNotContain(LitInterface2.FoliageDefine, LitInterface2.Mesh.Glsl);
    }

    [Fact]
    public void The_shaders_read_the_new_inputs()
    {
        var lit = LitShader.ReadResourceRaw("lit.frag");
        Assert.Contains("uniform vec4 yetiTranslucency;", lit);
        Assert.Contains("yetiShadePbrFoliage(", lit);
        Assert.Contains("yetiCoverage", lit);
        var lighting = LitShader.ReadResourceRaw("yeti_lighting.glsl");
        Assert.Contains("vec3 yetiShadePbr(vec3 albedo, float metallic, float roughness, float occlusion, vec3 position, vec3 n)", lighting); // kept for custom shaders
        Assert.Contains("yetiTransmission(", lighting);
        Assert.Contains("yetiSpecularOcclusion(", lighting);
        var foliage = LitShader.ReadResourceRaw("foliage.vert");
        Assert.Contains("uniform vec4 foliageBlade;", foliage);
        Assert.Contains("out float fragOcclusion;", foliage);
    }
}
