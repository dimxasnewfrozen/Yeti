using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The ray-tracing scene's debug view (M23b B1, <see cref="RayTracing.DebugViewVariable"/>): after a 3D camera has drawn,
/// a compute kernel (rt_debug_view.comp) traces one primary ray per pixel of its viewport through the frame's top level,
/// colours each hit by its instance and shades it by its face normal (read through the instance's record), and the
/// result is drawn over the camera's output. For checking by eye that the scene matches what the rasterizer drew.
/// </summary>
internal sealed class RayTracingDebugView
{
    /// <summary>The kernel's file.</summary>
    public const string KernelFile = "rt_debug_view.comp";

    /// <summary>The kernel's defines: ray queries.</summary>
    public const string Defines = "#define YETI_RAY_QUERY 1\n";

    private const string PassName = "ray tracing: debug view";

    private GpuShader _kernel;
    private GpuComputePipeline _pipeline;
    private bool _failed;
    private GpuTexture _image;
    private int _width, _height;
    private readonly uint[] _words = new uint[23];

    /// <summary>Where a failed compile is logged.</summary>
    public ILogger? Log { get; set; }

    /// <summary>
    /// Traces <paramref name="view"/>'s viewport through <paramref name="scene"/> and draws the result over
    /// <paramref name="surface"/> with <paramref name="batch"/>. Outside any pass; nothing when the scene isn't ready or the
    /// camera isn't a perspective 3D one.
    /// </summary>
    public void Draw(in CameraView view, in RenderSurface surface, Batch2D batch, RayTracingScene scene)
    {
        if (!scene.Ready || !view.Is3D || _failed || view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;
        if (!GpuInterop.HasDevice || GpuInterop.Device is not IGpuDevice2 device2 || GpuInterop.Commands(GpuInterop.Device) is not { } cmd
            || cmd is not ICommandListV2 { DrawsV2: true } list)
            return;
        if (_kernel.IsNull && !Compile(device2)) return;
        int width = view.ViewportWidth, height = view.ViewportHeight;
        var device = device2.V1;
        if (_image.IsNull || width != _width || height != _height)
        {
            if (!_image.IsNull) device.Destroy(_image);
            _image = device.CreateTexture(new TextureDesc(width, height, TextureFormat.Rgba8, TextureUsage.Storage | TextureUsage.Sampled, Name: "ray tracing debug view"));
            (_width, _height) = (width, height);
        }
        if (!Push(view, scene, device2.HeapIndexOf(_image).Value, width, height)) return;
        cmd.BeginComputePass([StorageBinding.Of(0, _image)], PassName);
        list.UseHeap([HeapUse.Traced(scene.TopLevel)]);
        list.PushConstants(MemoryMarshal.AsBytes(_words.AsSpan()));
        cmd.BindComputePipeline(_pipeline);
        cmd.Dispatch((width + 7) / 8, (height + 7) / 8);
        cmd.EndComputePass();

        batch.Begin(Batch2D.ForSurface(surface));
        try
        {
            float x = view.ViewportX, y = view.ViewportY, w = width, h = height;
            batch.CheckRenderBatchLimit(4);
            batch.SetTexture(_image);
            batch.BeginPrimitive(Batch2D.Quads);
            batch.SetColor(255, 255, 255, 255);
            batch.TexCoord(0, 0);
            batch.Vertex2(x, y);
            batch.TexCoord(0, 1);
            batch.Vertex2(x, y + h);
            batch.TexCoord(1, 1);
            batch.Vertex2(x + w, y + h);
            batch.TexCoord(1, 0);
            batch.Vertex2(x + w, y);
            batch.EndPrimitive();
        }
        finally
        {
            batch.End();
        }
    }

    /// <summary>The kernel's push words for <paramref name="view"/> (see rt_debug_view.comp); false for a view matrix that doesn't invert.</summary>
    private bool Push(in CameraView view, RayTracingScene scene, uint image, int width, int height)
    {
        var w = _words;
        var tlas = scene.TopLevelAddress;
        var records = scene.RecordsAddress;
        (w[0], w[1], w[2], w[3]) = ((uint)tlas, (uint)(tlas >> 32), (uint)records, (uint)(records >> 32));
        w[4] = image;
        w[5] = (uint)width | ((uint)height << 16);
        // The eye and axes from the view matrix itself (what the rasterizer drew with), not the camera entity's fields.
        if (!Matrix4x4.Invert(view.View, out var camera)) return false;
        var eye = camera.Translation;
        var right = Vector3.Normalize(new Vector3(camera.M11, camera.M12, camera.M13));
        var up = Vector3.Normalize(new Vector3(camera.M21, camera.M22, camera.M23));
        var forward = -Vector3.Normalize(new Vector3(camera.M31, camera.M32, camera.M33));
        // GL projection: x_ndc = M11 x / -z, y_ndc = M22 y / -z, so a pixel's ray is forward + ndc.x right / M11 + ndc.y up / M22.
        var tanX = view.Projection.M11 != 0 ? 1f / view.Projection.M11 : 1f;
        var tanY = view.Projection.M22 != 0 ? 1f / view.Projection.M22 : 1f;
        Set(w, 6, eye);
        Set(w, 9, forward);
        Set(w, 12, right * tanX);
        Set(w, 15, up * tanY);
        Set(w, 18, Vector3.Normalize(new Vector3(-0.4f, -1f, -0.3f)));
        w[21] = BitConverter.SingleToUInt32Bits(view.Far > 0 ? view.Far : 10000f);
        w[22] = BitConverter.SingleToUInt32Bits(view.Near > 0 ? view.Near : 0.01f);
        return true;
    }

    private static void Set(uint[] words, int at, Vector3 v)
    {
        words[at] = BitConverter.SingleToUInt32Bits(v.X);
        words[at + 1] = BitConverter.SingleToUInt32Bits(v.Y);
        words[at + 2] = BitConverter.SingleToUInt32Bits(v.Z);
    }

    private bool Compile(IGpuDevice2 device)
    {
        var result = device.CreateComputeShader2(new ComputeShaderDesc2(LitShader.ReadResourceRaw(KernelFile), "ray tracing debug view", Defines));
        if (!result.Ok)
        {
            _failed = true;
            Log?.LogWarning("The ray-tracing debug view's kernel failed to compile: {Log}", result.Log);
            return false;
        }
        _kernel = result.Shader;
        _pipeline = device.GetComputePipeline2(new ComputePipelineDesc(_kernel));
        return true;
    }

    /// <summary>Frees the kernel and the image.</summary>
    public void Unload()
    {
        if (!GpuInterop.HasDevice) return;
        var device = GpuInterop.Device;
        if (!_image.IsNull) device.Destroy(_image);
        if (!_kernel.IsNull) device.Destroy(_kernel);
        _image = default;
        _kernel = default;
        _failed = false;
    }
}
