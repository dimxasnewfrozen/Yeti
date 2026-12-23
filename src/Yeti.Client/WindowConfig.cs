using Yeti.Backend;

namespace Yeti.Client;

/// <summary>Window and frame settings for the client, and the backend it runs on.</summary>
public sealed record WindowConfig
{
    /// <summary>Window title. Defaults to <see cref="AppConfig.Name"/>.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// Initial width of the drawable area. With <see cref="ScaleWithDpi"/> on (the default) it is a logical size,
    /// multiplied by the display's content scale; with it off, physical pixels.
    /// </summary>
    public int Width { get; init; } = 1280;

    /// <summary>Initial height of the drawable area; logical or physical as for <see cref="Width"/>.</summary>
    public int Height { get; init; } = 720;

    /// <summary>
    /// Whether the window opens at <see cref="Width"/> × <see cref="Height"/> times the display's content scale
    /// (<see cref="Graphics.Window.ContentScale"/>), clamped to the monitor's usable area: 1280×720 opens as 1920×1080
    /// on a 150% display. Default true. Off, the size is taken as physical pixels. Either way the window, the mouse and
    /// rendering all work in physical pixels; only the initial size changes.
    /// </summary>
    public bool ScaleWithDpi { get; init; } = true;

    /// <summary>Open the window maximized (windowed, filling the monitor's usable area). Default false.</summary>
    public bool Maximized { get; init; }

    /// <summary>Whether the window can be resized.</summary>
    public bool Resizable { get; init; } = true;

    /// <summary>Sync presentation to the display refresh rate.</summary>
    public bool VSync { get; init; } = true;

    /// <summary>Frame cap; 0 = uncapped with VSync off, or the monitor's refresh rate with VSync on (see <see cref="Yeti.Graphics.Window.VSync"/>).</summary>
    public int TargetFps { get; init; }

    /// <summary>
    /// Multisample anti-aliasing samples for the window's framebuffer: 0 turns it off, 4 (the default) is 4x MSAA. The
    /// native Vulkan and SDL3 backends support 2, 4 and 8, using the highest power of two the GPU allows up to this
    /// value. The raylib backend can only request 4 samples, so there any positive value means 4x and a warning is
    /// logged for other values. Render targets and post-processing buffers are not multisampled.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public int MsaaSamples
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 4;


    /// <summary>
    /// Which optional client features <see cref="ClientPlugin"/> adds; <see cref="ClientFeatures.All"/> by default. Clear
    /// a flag to leave that feature out, e.g. <c>ClientFeatures.All &amp; ~ClientFeatures.Audio</c>. The
    /// <see cref="ClientFeatures"/> remarks list what each adds.
    /// </summary>
    public ClientFeatures Features { get; init; } = ClientFeatures.All;

    /// <summary>Color the window is cleared to each frame, before any camera draws.</summary>
    public Color ClearColor { get; init; } = new(24, 26, 33, 255);

    /// <summary>Start fullscreen, in <see cref="FullscreenMode"/>. Change it at runtime with <see cref="Graphics.Window.Fullscreen"/>.</summary>
    public bool Fullscreen { get; init; }

    /// <summary>Borderless (the default) or exclusive fullscreen; see <see cref="Graphics.Window.FullscreenMode"/>.</summary>
    public Graphics.FullscreenMode FullscreenMode { get; init; }

    /// <summary>The monitor to open on (an index into <see cref="Graphics.Window.Monitors"/>); null = the system's choice. An index with no monitor is ignored.</summary>
    public int? Monitor { get; init; }

    /// <summary>Exit when Escape is pressed (raylib default). Off by default; games usually use Escape for menus.</summary>
    public bool ExitOnEscape { get; init; }

    /// <summary>
    /// The font file for text that names no font (<see cref="Graphics.Fonts.Default"/>), relative to the asset root: used when
    /// it exists. <c>default-font.ttf</c> by default; empty for none, which keeps the built-in pixel font.
    /// </summary>
    public string DefaultFont { get; init; } = "default-font.ttf";

    /// <summary>
    /// The platform and graphics backend to run on; null (the default) is raylib with OpenGL 3.3, so most games leave it
    /// out. Backend packages provide the instances; naming one needs a direct reference to its package (for example
    /// <c>RaylibBackend.Create()</c> needs the <c>Yeti.Backend.Raylib</c> package: <c>Yeti.Client</c>'s own reference
    /// to it doesn't expose its types).
    /// </summary>
    public ClientBackend? Backend { get; init; }

    /// <summary>
    /// Where a backend that compiles shaders at run time (SDL3) caches them between runs. Null (the default) is the
    /// per-user <c>&lt;local app data&gt;/Yeti/&lt;app name&gt;/shader-cache</c>; an empty string turns the disk cache off
    /// (every run compiles the shaders the engine doesn't ship precompiled). The raylib backend ignores it.
    /// </summary>
    public string? ShaderCacheDirectory { get; init; }

    /// <summary>
    /// How many GPU timestamps one frame may record on a backend that has them (the native Vulkan backend): the render
    /// graph times each pass with two, the frame profiler each timed section with two. The default, 512, times 256;
    /// past the limit further timestamps are dropped (logged once). 0 or less means the default. Other backends ignore it.
    /// </summary>
    public int GpuTimestampsPerFrame { get; init; } = 512;

    /// <summary>
    /// How many textures the native Vulkan backend's bindless heap holds (every sampled or storage texture takes one slot
    /// while it exists; render targets and fonts count too). The default, 16,384, fits large open worlds; past it the
    /// backend warns once and further textures read as white in engine shaders. The GPU's own limit caps it. 0 or less
    /// means the default. Other backends ignore it.
    /// </summary>
    public int GpuHeapTextures { get; init; } = DefaultGpuHeapTextures;

    /// <summary>
    /// How many samplers the native Vulkan backend's bindless heap holds (one per distinct filter and wrap combination the
    /// game uses, so few are ever made). The default is 256; 0 or less means the default. Other backends ignore it.
    /// </summary>
    public int GpuHeapSamplers { get; init; } = DefaultGpuHeapSamplers;

    /// <summary>
    /// How many storage buffers the native Vulkan backend's bindless heap holds (per-draw data, lights, particle and
    /// foliage state). The default is 4,096; 0 or less means the default. Other backends ignore it.
    /// </summary>
    public int GpuHeapBuffers { get; init; } = DefaultGpuHeapBuffers;

    /// <summary>The default of <see cref="GpuHeapTextures"/>: 16,384.</summary>
    public const int DefaultGpuHeapTextures = 16384;

    /// <summary>The default of <see cref="GpuHeapSamplers"/>: 256.</summary>
    public const int DefaultGpuHeapSamplers = 256;

    /// <summary>The default of <see cref="GpuHeapBuffers"/>: 4,096.</summary>
    public const int DefaultGpuHeapBuffers = 4096;

    /// <summary>
    /// This config with the player's <paramref name="settings"/> laid over it: every field the settings set (size, mode,
    /// monitor, vsync, frame cap, MSAA) replaces the config's. A size from the settings is in physical pixels, so it also
    /// turns <see cref="ScaleWithDpi"/> off. The backend isn't applied here: it needs the game's
    /// <see cref="Graphics.ClientBackends"/>, which <see cref="Graphics.GraphicsSettingsPlugin"/> consults. A game that
    /// builds its own config without the plugin can call this itself.
    /// </summary>
    public WindowConfig With(Graphics.GraphicsSettings? settings)
    {
        if (settings == null) return this;
        var c = this;
        if (settings.Width is > 0 and var w && settings.Height is > 0 and var h) c = c with { Width = w, Height = h, ScaleWithDpi = false };
        if (settings.Mode is { } mode)
        {
            c = c with { Fullscreen = mode != Graphics.WindowDisplayMode.Windowed };
            if (mode != Graphics.WindowDisplayMode.Windowed)
                c = c with { FullscreenMode = mode == Graphics.WindowDisplayMode.Exclusive ? Graphics.FullscreenMode.Exclusive : Graphics.FullscreenMode.Borderless };
        }
        if (settings.Monitor is >= 0 and var monitor) c = c with { Monitor = monitor };
        if (settings.VSync is { } vsync) c = c with { VSync = vsync };
        if (settings.TargetFps is >= 0 and var fps) c = c with { TargetFps = fps };
        if (settings.MsaaSamples is >= 0 and var msaa) c = c with { MsaaSamples = msaa };
        return c;
    }
}
