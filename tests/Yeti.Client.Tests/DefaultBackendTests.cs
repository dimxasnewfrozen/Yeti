using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M23b (D-077): the default backend's chain, native Vulkan, then SDL3, then raylib, decided from probes before any
/// window opens; fed fake probe results here, so it runs the same on any machine.
/// </summary>
public class DefaultBackendTests
{
    private static readonly NativeProbe NoDriver = new(NativeVulkan.None, "no Vulkan loader");
    private static readonly NativeProbe Below = new(NativeVulkan.BelowBaseline, "Old GPU lacks drawIndirectCount");
    private static readonly NativeProbe Meets = new(NativeVulkan.Baseline, "Good GPU, the best discrete GPU that meets the baseline");
    private static readonly Sdl3Probe SdlOk = new(true, "SDL3 can create a vulkan GPU device");
    private static readonly Sdl3Probe SdlNo = new(false, "SDL3 can't create a vulkan GPU device");

    private static Func<T> Never<T>() => () => throw new Xunit.Sdk.XunitException("this probe should not run");

    [Fact]
    public void Baseline_met_picks_native_Vulkan_without_asking_SDL3()
    {
        var choice = DefaultBackend.Choose(macOS: false, () => Meets, Never<Sdl3Probe>());
        Assert.Equal(ClientBackends.Vulkan, choice.Name);
        Assert.False(choice.Degraded);
        Assert.Contains("Good GPU", choice.LogLine);
    }

    [Fact]
    public void Below_the_baseline_picks_SDL3_when_its_device_can_run()
    {
        var choice = DefaultBackend.Choose(macOS: false, () => Below, () => SdlOk);
        Assert.Equal(ClientBackends.Sdl3, choice.Name);
        Assert.Contains("below the native baseline", choice.LogLine);
    }

    [Fact]
    public void Below_the_baseline_without_an_SDL3_device_picks_raylib()
    {
        var choice = DefaultBackend.Choose(macOS: false, () => Below, () => SdlNo);
        Assert.Equal(ClientBackends.Raylib, choice.Name);
        Assert.True(choice.Degraded);
    }

    [Fact]
    public void No_Vulkan_driver_picks_raylib_without_starting_SDL()
    {
        var choice = DefaultBackend.Choose(macOS: false, () => NoDriver, Never<Sdl3Probe>());
        Assert.Equal(ClientBackends.Raylib, choice.Name);
        Assert.True(choice.Degraded);
        Assert.StartsWith("No Vulkan driver (no Vulkan loader): using raylib (OpenGL 3.3)", choice.LogLine);
    }

    [Fact]
    public void A_probe_that_throws_counts_as_unsupported()
    {
        Assert.Equal(ClientBackends.Raylib, DefaultBackend.Choose(false, () => throw new DllNotFoundException("vulkan-1"), Never<Sdl3Probe>()).Name);
        Assert.Equal(ClientBackends.Raylib, DefaultBackend.Choose(false, () => Below, () => throw new InvalidOperationException("SDL")).Name);
        Assert.Equal(ClientBackends.Raylib, DefaultBackend.Choose(true, Never<NativeProbe>(), () => throw new InvalidOperationException("SDL")).Name);
    }

    [Fact]
    public void MacOS_uses_SDL3_on_Metal_and_never_probes_native()
    {
        var choice = DefaultBackend.Choose(macOS: true, Never<NativeProbe>(), () => new Sdl3Probe(true, "metal"));
        Assert.Equal(ClientBackends.Sdl3, choice.Name);
        Assert.Contains("Metal", choice.LogLine);
        Assert.Equal(ClientBackends.Raylib, DefaultBackend.Choose(macOS: true, Never<NativeProbe>(), () => SdlNo).Name);
    }

    [Fact]
    public void The_default_path_without_Vulkan_never_throws_and_runs_raylib()
    {
        var log = new ListLogger();
        var choice = DefaultBackend.Choose(macOS: false, () => NoDriver, Never<Sdl3Probe>());
        var app = new App();
        app.AddPlugin(new ClientPlugin { DefaultBackendFactory = l => DefaultBackend.Create(choice, log) }); // opens no window

        Assert.Equal(ClientBackends.Raylib, app.Resources.Get<IPlatform>().Name);
        var line = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("using raylib (OpenGL 3.3)", line.Message);
    }

    [Fact]
    public void An_explicit_backend_is_never_probed_or_switched()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = DefaultBackend.CreateSdl3() })
        {
            DefaultBackendFactory = _ => throw new Xunit.Sdk.XunitException("the default backend should not be asked for"),
        });
        Assert.Equal(ClientBackends.Sdl3, app.Resources.Get<IPlatform>().Name);
    }

    [Theory]
    [InlineData(ClientBackends.Vulkan)]
    [InlineData(ClientBackends.Sdl3)]
    [InlineData(ClientBackends.Raylib)]
    public void Create_makes_the_chosen_backend(string name)
    {
        var backend = DefaultBackend.Create(new BackendChoice(name, "test", Degraded: false, "API"), log: null);
        Assert.Equal(name, backend.Name);
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }
}
