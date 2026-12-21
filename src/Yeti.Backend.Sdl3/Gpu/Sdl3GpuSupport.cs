using SDL3;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// Whether SDL3 can create its GPU device on this machine (<see cref="SdlGpu.Platform"/>'s driver: Vulkan, or Metal on
/// macOS), asked before any window exists so the default backend can choose raylib instead (M23b, D-077). It runs
/// SDL's own check (<c>SDL_GPUSupportsShaderFormats</c>, which loads the driver and looks for a suitable GPU without
/// creating a device), starting SDL's video subsystem for it and stopping it again if it wasn't running. Never throws.
/// </summary>
internal static class Sdl3GpuSupport
{
    /// <summary>Probes this machine; the reason says what SDL reported. Start-up only, on the main thread.</summary>
    public static (bool Supported, string Reason) Probe()
    {
        var (driver, formats) = SdlGpu.Platform;
        try
        {
            var started = false;
            if (SDL.WasInit(SDL.InitFlags.Video) == 0)
            {
                SDL.SetHint(SDL.Hints.NoSignalHandlers, "1"); // as Sdl3Platform sets it: Ctrl+C still ends the process
                if (!SDL.InitSubSystem(SDL.InitFlags.Video)) return (false, "SDL3 could not start its video subsystem: " + SDL.GetError());
                started = true;
            }
            // SDL logs its own "driver unsupported" error; the caller's one line says it better.
            var priority = SDL.GetLogPriority(SDL.LogCategory.GPU);
            SDL.SetLogPriority(SDL.LogCategory.GPU, SDL.LogPriority.Critical);
            try
            {
                return SDL.GPUSupportsShaderFormats(formats, driver)
                    ? (true, $"SDL3 can create a {driver} GPU device")
                    : (false, $"SDL3 can't create a {driver} GPU device" + (SDL.GetError() is { Length: > 0 } error ? ": " + error : ""));
            }
            finally
            {
                SDL.SetLogPriority(SDL.LogCategory.GPU, priority);
                if (started) SDL.QuitSubSystem(SDL.InitFlags.Video);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return (false, "SDL3's native library could not be loaded: " + e.Message);
        }
    }
}
