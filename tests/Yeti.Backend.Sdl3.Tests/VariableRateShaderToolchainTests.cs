using Yeti.Graphics;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M23b B4 (D-077): variable-rate shading's programs compile for the native full tier and pass SPIRV-Tools' validator
/// with no GPU: the rate image kernel (compiled at run time, not seeded) and the device self-test's program.
/// </summary>
public class VariableRateShaderToolchainTests
{
    [Fact]
    public void The_rate_kernel_passes_spirv_validation()
    {
        var source = ShaderInterface2.PrepareCompute(LitShader.ReadResourceRaw(ShadingRateImages.KernelFile), "", null, ShaderTarget2.Full);
        var result = NativeShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(source, ShadingRateImages.KernelFile), validate: true);
        Assert.True(result.Shader != null, result.Log);
    }

    [Fact]
    public void The_self_tests_program_passes_spirv_validation()
    {
        var desc = new ShaderDesc(ShaderInterface2.Prepare(ShadingRateSelfTest.Vertex, ShaderStage.Vertex, "", null, ShaderTarget2.Full),
            ShaderInterface2.Prepare(ShadingRateSelfTest.Fragment, ShaderStage.Fragment, "", null, ShaderTarget2.Full), "shading rate self-test");
        var result = NativeShaderCompiler.CompileUncached(desc, validate: true);
        Assert.True(result.Program != null, result.Log);
    }

    [Theory]
    [InlineData(16u, 16u, 16)] // NVIDIA: 16 only
    [InlineData(8u, 8u, 8)] // AMD RDNA2: 8 only
    [InlineData(8u, 32u, 16)] // a range: 16
    [InlineData(32u, 32u, 32)]
    [InlineData(0u, 16u, 16)] // the minimum unknown
    [InlineData(4u, 4u, 0)] // below the kernel's 8×8 workgroup: no VRS
    public void The_texel_size_is_16_within_the_devices_range(uint minimum, uint maximum, int expected) =>
        Assert.Equal(expected, Yeti.Backend.Vulkan.VulkanCaps.ShadingRateTexel(minimum, maximum));
}
