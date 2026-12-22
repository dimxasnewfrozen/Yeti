using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>
/// The M23b review's blocker (rule 7): <see cref="Renderer3D.UpdateRayTracing"/> runs every frame with a 3D camera on every
/// backend, so the ray-tracing scene, the ray-traced effects' decision and variable-rate shading's decision allocate nothing
/// in a steady frame: with ray tracing and VRS at their defaults (Off), and with both On on a device that can't (each
/// fallback line logged once, with the device's name, then nothing).
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class RayTracingFrameAllocationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_steady_frame_updating_ray_tracing_and_vrs_allocates_nothing(bool on)
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var rayTracing = new RayTracing();
            var variableRate = new VariableRateShading();
            if (on)
            {
                rayTracing.Mode = RayTracingMode.Auto;
                rayTracing.Shadows.Mode = rayTracing.AmbientOcclusion.Mode = rayTracing.Reflections.Mode =
                    rayTracing.GlobalIllumination.Mode = RayTracedEffectMode.On;
                variableRate.Mode = VariableRateShadingMode.On;
            }
            var log = new ListLogger();
            var renderer = new Renderer3D(new Lighting(), null!, null!, []);
            renderer.RayTracing = new RayTracingScene(rayTracing);
            renderer.RayTraced = new RayTracedFrame(rayTracing, renderer.RayTracing) { Log = log };
            renderer.VariableRate = new ShadingRateImages(variableRate) { Log = log };

            void Frames()
            {
                for (var i = 0; i < 10; i++)
                    renderer.UpdateRayTracing();
            }
            Frames(); // warm up: the one-time fallback lines
            Allocations.AssertNone(Frames);

            Assert.False(renderer.RayTraced.Shadows || renderer.RayTraced.Occlusion || renderer.RayTraced.Reflections || renderer.RayTraced.GlobalIllumination);
            Assert.False(renderer.VariableRate.Active);
            if (on)
            {
                Assert.Equal(5, log.Lines.Count); // four effects and VRS, once each
                Assert.All(log.Lines, l => Assert.Contains("on recording ", l, StringComparison.Ordinal));
            }
            else
            {
                Assert.Empty(log.Lines);
            }
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
