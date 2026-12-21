using Yeti.Graphics;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M23b B2 (D-077): the ray-traced effects' programs compile for the native full tier and pass SPIRV-Tools' validator with
/// no GPU: the lit, skinned lit, terrain and meshlet twins' ray-traced shadows variants (compiled at run time, not seeded),
/// and the occlusion and reflection kernels. M23b B3a: the global illumination variants (alone and with the shadows) and
/// the probe kernels.
/// </summary>
public class RayTracedShaderToolchainTests
{
    public static TheoryData<string> Lits() => ["lit (v2)", "lit (skinned, v2)", "terrain (v2)"];

    [Theory]
    [MemberData(nameof(Lits))]
    public void A_lit_twins_ray_traced_shadows_variant_passes_spirv_validation(string name)
    {
        var p = EnginePrograms.Native().First(x => x.Name == name);
        var traced = p with { Defines = p.Defines + LitInterface2.RayTracedShadowsDefines, Name = p.Name + " (ray-traced shadows)" };
        var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(traced), validate: true);
        Assert.True(result.Program != null, Explain(result.Log, ShaderInterface2.Prepare(traced.Fragment, ShaderStage.Fragment, traced.Defines, traced.Include, ShaderTarget2.Full)));
        // The demote extension and the ray query capability made it into the fragment stage.
        var fragment = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.Program!.Fragment.Code).ToArray();
        Assert.Contains(4472u, Capabilities(fragment)); // RayQueryKHR
        Assert.Contains(5379u, Capabilities(fragment)); // DemoteToHelperInvocation
    }

    public static TheoryData<string, int> GiVariants()
    {
        var data = new TheoryData<string, int>();
        foreach (var name in (string[])["lit (v2)", "lit (skinned, v2)", "terrain (v2)"])
        {
            data.Add(name, V2Twin.GlobalIlluminationVariant);
            data.Add(name, V2Twin.ShadowsVariant | V2Twin.GlobalIlluminationVariant);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(GiVariants))]
    public void A_lit_twins_global_illumination_variant_passes_spirv_validation(string name, int variant)
    {
        var p = EnginePrograms.Native().First(x => x.Name == name);
        var traced = p with { Defines = p.Defines + LitInterface2.RayTracedDefines(variant), Name = p.Name + " (" + LitInterface2.RayTracedName(variant) + ")" };
        var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(traced), validate: true);
        Assert.True(result.Program != null, Explain(result.Log, ShaderInterface2.Prepare(traced.Fragment, ShaderStage.Fragment, traced.Defines, traced.Include, ShaderTarget2.Full)));
        var fragment = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.Program!.Fragment.Code).ToArray();
        Assert.Equal(variant != V2Twin.GlobalIlluminationVariant, Capabilities(fragment).Contains(4472u)); // ray queries only with the shadows
    }

    [Fact]
    public void The_meshlet_lit_twins_global_illumination_variant_passes_spirv_validation()
    {
        var (name, task, mesh, fragment, defines) = LitInterface2.MeshletPrograms(EnginePrograms.LightDefines()).First(p => p.Name == "lit (meshlets, v2)");
        defines += LitInterface2.RayTracedDefines(V2Twin.ShadowsVariant | V2Twin.GlobalIlluminationVariant);
        var result = NativeShaderCompiler.CompileMeshUncached(ShaderInterface2.PrepareMesh(task, task: true, defines, LitInterface2.Include),
            ShaderInterface2.PrepareMesh(mesh, task: false, defines, LitInterface2.Include),
            ShaderInterface2.Prepare(fragment, ShaderStage.Fragment, defines, LitInterface2.Include, ShaderTarget2.Full), name, validate: true);
        Assert.True(result.Program != null, result.Log);
    }

    [Fact]
    public void The_meshlet_lit_twins_ray_traced_shadows_variant_passes_spirv_validation()
    {
        var (name, task, mesh, fragment, defines) = LitInterface2.MeshletPrograms(EnginePrograms.LightDefines()).First(p => p.Name == "lit (meshlets, v2)");
        defines += LitInterface2.RayTracedShadowsDefines;
        var result = NativeShaderCompiler.CompileMeshUncached(ShaderInterface2.PrepareMesh(task, task: true, defines, LitInterface2.Include),
            ShaderInterface2.PrepareMesh(mesh, task: false, defines, LitInterface2.Include),
            ShaderInterface2.Prepare(fragment, ShaderStage.Fragment, defines, LitInterface2.Include, ShaderTarget2.Full), name, validate: true);
        Assert.True(result.Program != null, result.Log);
    }

    [Theory]
    [InlineData(RayTracedFrame.OcclusionKernel)]
    [InlineData(RayTracedFrame.ReflectionKernel)]
    [InlineData(RayTracedFrame.ResolveKernel)]
    [InlineData(RayTracingDebugView.KernelFile)]
    [InlineData(RayTracedFrame.GiTraceKernel)]
    [InlineData(RayTracedFrame.GiProbesKernel)]
    [InlineData(RayTracedFrame.GiBlendKernel)]
    public void A_ray_tracing_kernel_passes_spirv_validation(string file)
    {
        var source = ShaderInterface2.PrepareCompute(LitShader.ReadResourceRaw(file), RayTracedFrame.KernelDefines, RayTracedFrame.Include, ShaderTarget2.Full);
        var result = NativeShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(source, file), validate: true);
        Assert.True(result.Shader != null, Explain(result.Log, source));
    }

    [Fact]
    public void The_v1_lit_shaders_never_see_the_ray_tracing_include()
    {
        // GL and SDL3 compile yeti_lighting.glsl too: there the include is empty and discard stays discard.
        Assert.Equal("", GpuProgram.EngineInclude(RayTracedFrame.IncludeFile));
        Assert.Equal("", GpuProgram.EngineInclude(RayTracedFrame.GiIncludeFile));
        var lit = LitShader.Preprocess(LitShader.ReadResource("lit.frag"), "");
        Assert.DoesNotContain("rayQueryEXT", lit, StringComparison.Ordinal);
        Assert.Contains("#define YETI_DISCARD discard", lit, StringComparison.Ordinal);
    }

    private static List<uint> Capabilities(uint[] words)
    {
        var caps = new List<uint>();
        for (var i = 5; i < words.Length && words[i] >> 16 != 0; i += (int)(words[i] >> 16))
            if ((words[i] & 0xFFFF) == 17) caps.Add(words[i + 1]);
        return caps;
    }

    /// <summary>The log, with the lines of the prepared source that the errors name (file index and line).</summary>
    private static string Explain(string log, string source)
    {
        var lines = source.Split('\n');
        var text = new System.Text.StringBuilder(log);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(log, @"ERROR: (\d+):(\d+):"))
        {
            int file = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), line = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            var current = -1;
            var number = 0;
            foreach (var l in lines)
            {
                var d = System.Text.RegularExpressions.Regex.Match(l, @"^#line (\d+) (\d+)");
                if (d.Success)
                {
                    number = int.Parse(d.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - 1;
                    current = int.Parse(d.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                    continue;
                }
                number++;
                if (current == file && number == line) text.Append("\n  ").Append(file).Append(':').Append(line).Append(": ").Append(l);
            }
        }
        return text.ToString();
    }
}
