using System.Text.RegularExpressions;
using Yeti.Graphics;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M23b B5c: the before and after examples of docs/guides/shader-migration.md, read from the page itself. Every example
/// compiles through the SDL3 toolchain as its v1 text (what SDL3 and raylib compile), and through the native toolchain
/// as its v2 twin (validated as the layers would), with no GPU. The device tests
/// (<see cref="Vulkan.VulkanUserShaderDeviceTests"/>) draw each pair and compare the pixels.
/// </summary>
public sealed partial class ShaderMigrationGuideTests
{
    [GeneratedRegex(@"<!-- example: (?<name>[\w-]+) -->\s*```glsl\n(?<code>.*?)```", RegexOptions.Singleline)]
    private static partial Regex ExampleRegex();

    /// <summary>The guide's examples by name (surface-before, surface-after, vertex-before, vertex-after, screen-before, screen-after).</summary>
    internal static Dictionary<string, string> Examples()
    {
        var path = Path.Combine(ImportSnapshot.RepoRoot(AppContext.BaseDirectory), "docs", "guides", "shader-migration.md");
        var text = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        return ExampleRegex().Matches(text).ToDictionary(m => m.Groups["name"].Value, m => m.Groups["code"].Value, StringComparer.Ordinal);
    }

    [Fact]
    public void The_guide_has_a_glsl330_and_an_interface2_version_of_each_example()
    {
        var examples = Examples();
        foreach (var kind in (string[])["surface", "vertex", "screen"])
        {
            Assert.Equal(UserShaderForm.Glsl330, UserShaders2.FormOf(examples[kind + "-before"]));
            Assert.Equal(UserShaderForm.Interface2, UserShaders2.FormOf(examples[kind + "-after"]));
        }
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public void The_guides_surface_shader_and_its_shadow_variant_compile_for_both_tiers(string version)
    {
        var examples = Examples();
        var fragment = examples["surface-" + version];
        var vertex = examples["vertex-" + version];
        var lightDefines = EnginePrograms.LightDefines();
        foreach (var shadow in (bool[])[false, true])
        {
            var v1Defines = lightDefines + (version == "after" ? UserShaders2.V1Defines : "") + (shadow ? UserShaders2.ShadowDefine : "");
            var v1Fragment = shadow ? LitShader.ReadResource("shadow.frag") : UserShaders2.ForV1(fragment);
            var v1 = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(new Sdl3SeedProgram("guide", UserShaders2.ForV1(vertex), v1Fragment, v1Defines),
                EnginePrograms.Include));
            Assert.True(v1.Program != null, v1.Log);
            var (desc, _) = UserShaders2.SurfaceDesc(vertex, shadow ? null : fragment, shadow, skinned: false, lightDefines, "guide", v1.Program.Reflection);
            AssertNative(desc);
        }
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public void The_guides_screen_shader_compiles_for_both_tiers(string version)
    {
        var fragment = Examples()["screen-" + version];
        var v1 = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(new Sdl3SeedProgram("guide", LitShader.ReadResource("post.vert"), UserShaders2.ForV1(fragment),
            version == "after" ? UserShaders2.V1Defines : ""), EnginePrograms.Include));
        Assert.True(v1.Program != null, v1.Log);
        Assert.True(v1.Program.Reflection.Find("vignette") >= 0 && v1.Program.Reflection.FindTexture("grain") >= 0);
        var (desc, family) = UserShaders2.ScreenDesc(fragment, "guide");
        Assert.Equal(["texture0", "grain"], family.Samplers!);
        AssertNative(desc);
    }

    private static void AssertNative(in ShaderDesc2 desc)
    {
        var prepared = new ShaderDesc(ShaderInterface2.Prepare(desc.VertexSource, ShaderStage.Vertex, desc.Defines, desc.Include, ShaderTarget2.Full),
            ShaderInterface2.Prepare(desc.FragmentSource, ShaderStage.Fragment, desc.Defines, desc.Include, ShaderTarget2.Full), desc.Name);
        var result = NativeShaderCompiler.CompileUncached(prepared, validate: true);
        Assert.True(result.Program != null, result.Log);
    }
}
