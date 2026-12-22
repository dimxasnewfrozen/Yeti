using System.Runtime.InteropServices;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M23b B1 (D-077): ray-query programs through the native toolchain with no GPU. The self-test's kernel and the debug
/// view's kernel compile as GL_EXT_ray_query to SPIR-V 1.6, pass SPIRV-Tools' validator for Vulkan 1.3 (as
/// <see cref="NativeSpirvValidationTests"/> runs it), declare the RayQueryKHR capability, and reach the top level through
/// its device address (OpConvertUToAccelerationStructureKHR: no descriptor); a program without the define has none of it.
/// </summary>
public class RayQueryToolchainTests
{
    private const uint SpirV16 = 0x00010600;
    private const ushort OpCapability = 17, OpConvertUToAccelerationStructureKHR = 4447;
    private const uint CapabilityRayQueryKHR = 4472;

    public static TheoryData<string> Kernels => ["self-test", "debug view"];

    private static string Source(string name) => name == "self-test"
        ? ShaderInterface2.PrepareCompute(RayQuerySelfTest.Kernel, RayQuerySelfTest.KernelDefines, null, ShaderTarget2.Full)
        : ShaderInterface2.PrepareCompute(Yeti.Graphics.LitShader.ReadResourceRaw(Yeti.Graphics.RayTracingDebugView.KernelFile),
            Yeti.Graphics.RayTracingDebugView.Defines, null, ShaderTarget2.Full);

    [Theory]
    [MemberData(nameof(Kernels))]
    public void Ray_query_kernels_compile_to_valid_spirv_16_with_ray_queries_by_address(string name)
    {
        var result = NativeShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(Source(name), name), validate: true);
        Assert.True(result.Shader != null, result.Log);
        var words = MemoryMarshal.Cast<byte, uint>(result.Shader!.Code);
        Assert.Equal(0x07230203u, words[0]);
        Assert.Equal(SpirV16, words[1]);
        var (capability, convert) = Scan(words);
        Assert.True(capability, "no RayQueryKHR capability");
        Assert.True(convert, "no OpConvertUToAccelerationStructureKHR: the top level isn't reached by its address");
    }

    [Fact]
    public void A_kernel_without_the_define_has_no_ray_queries()
    {
        var source = ShaderInterface2.PrepareCompute("layout(local_size_x = 1) in;\nvoid main() { }\n", "", null, ShaderTarget2.Full);
        var result = NativeShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(source, "plain"), validate: true);
        Assert.True(result.Shader != null, result.Log);
        Assert.False(Scan(MemoryMarshal.Cast<byte, uint>(result.Shader!.Code)).Capability);
    }

    private static (bool Capability, bool Convert) Scan(ReadOnlySpan<uint> words)
    {
        bool capability = false, convert = false;
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            var op = (ushort)(words[i] & 0xFFFF);
            if (op == OpCapability && words[i + 1] == CapabilityRayQueryKHR) capability = true;
            if (op == OpConvertUToAccelerationStructureKHR) convert = true;
            i += Math.Max(1, count);
        }
        return (capability, convert);
    }
}
