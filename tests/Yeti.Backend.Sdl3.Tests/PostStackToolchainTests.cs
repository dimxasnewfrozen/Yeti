using Yeti.Graphics;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M22 S3 (D-076): the auto-exposure kernels through the SDL3 toolchain (SPIR-V and MSL, no GPU): they compile, and
/// declare what <see cref="PostProcessor"/> binds (the histogram as a read-write buffer, the state as a read-write
/// texture, the scene and the previous state as samplers). The fragment programs compile with every engine program
/// (<see cref="ShaderToolchainTests"/>).
/// </summary>
public sealed class PostStackToolchainTests
{
    [Fact]
    public void The_exposure_kernels_compile_to_spirv_and_msl()
    {
        foreach (var target in (Sdl3ShaderTarget[])[Sdl3ShaderTarget.Spirv, Sdl3ShaderTarget.Msl])
        {
            foreach (var file in PostProcessor.KernelFiles)
            {
                var result = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(PostProcessor.PrepareKernel(file, GpuConventions.Sdl3), file), target);
                Assert.True(result.Shader != null, result.Log);
                Assert.Single(result.Shader.ReadWriteBuffers);
                Assert.Empty(result.Shader.ReadOnlyBuffers);
            }
        }
        var histogram = GlslDeclarations.ReflectCompute(PostProcessor.PrepareKernel("exposure_histogram.comp", GpuConventions.Sdl3));
        Assert.Equal((16, 16), (histogram.WorkgroupSize.X, histogram.WorkgroupSize.Y));
        Assert.True(histogram.FindTexture("sceneColor") >= 0);
        var adapt = GlslDeclarations.ReflectCompute(PostProcessor.PrepareKernel("exposure_adapt.comp", GpuConventions.Sdl3));
        Assert.Equal(PostProcessor.HistogramBins, adapt.WorkgroupSize.X);
        Assert.Contains(adapt.Storage, s => s.Texture && s.Writable && s.Slot == 1);
        Assert.True(adapt.FindTexture("previous") >= 0);
    }
}
