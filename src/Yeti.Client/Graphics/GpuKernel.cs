using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// A compiled compute kernel (or, without a pipeline, a draw program) with its uniform block: what the GPU features
/// (particles, foliage, fog, exposure, reflections, meshlet occlusion) dispatch.
/// </summary>
internal sealed class GpuKernel(GpuShader shader, ShaderReflection reflection, GpuComputePipeline pipeline)
{
    /// <summary>The device program.</summary>
    public GpuShader Shader { get; } = shader;

    /// <summary>The uniforms and samplers it declares.</summary>
    public ShaderReflection Reflection { get; } = reflection;

    /// <summary>Its compute pipeline; default for a draw program.</summary>
    public GpuComputePipeline Pipeline { get; } = pipeline;

    /// <summary>The uniform values as last written; a v2 twin's record copies them.</summary>
    public byte[] Block { get; } = new byte[Math.Max(16, reflection.BlockSize)];

    /// <summary>The kernel's v2 twin, which dispatches in its place on the full tier; null on the portable tier.</summary>
    public KernelTwin? V2 { get; set; }

    /// <summary>The uniform called <paramref name="name"/>, or -1.</summary>
    public int Find(string name) => Reflection.Find(name);

    /// <summary>A writer into <see cref="Block"/>.</summary>
    public UniformWriter Begin() => new(Shader, Reflection, Block);

    /// <summary>Destroys the program and its twin (deferred until the GPU is done with them).</summary>
    public void Release(IGpuDevice device)
    {
        if (!Shader.IsNull) device.Destroy(Shader);
        V2?.Release(device);
    }
}
