namespace Yeti.Backend.Sdl3;

/// <summary>
/// The SDL3 backend: an SDL3 window and input, and SDL's GPU API on Vulkan (Windows and Linux) or Metal (macOS,
/// experimental: CI-built and its shaders Metal-compiled, not yet seen rendering). Yeti picks it when the GPU doesn't
/// meet the native Vulkan backend's baseline, and on macOS; <c>WindowConfig.Backend = Sdl3Backend.Create()</c> asks for
/// it.
/// </summary>
/// <remarks>
/// Needs a Vulkan driver (Metal on macOS). Audio and image and font decoding stay on raylib's CPU code, so raylib's native library ships
/// too (on Linux it needs <c>libX11.so.6</c>). Shaders are compiled to SPIR-V at run time and cached
/// (<c>WindowConfig.ShaderCacheDirectory</c>); on Metal they are translated from SPIR-V to MSL. See the "Choosing a backend" guide.
/// </remarks>
public static class Sdl3Backend
{
    /// <summary>Creates an SDL3 backend for one app's <c>WindowConfig</c>.</summary>
    public static ClientBackend Create() => new Sdl3ClientBackend();
}

/// <summary>The SDL3 <see cref="ClientBackend"/>.</summary>
internal sealed class Sdl3ClientBackend : ClientBackend
{
    /// <inheritdoc />
    public override string Name => "sdl3";

    /// <summary>The platform (window, input, clipboard, cursor; audio through raylib) and, from it, the GPU device.</summary>
    internal override IPlatform CreatePlatform() => new Sdl3Platform();

    /// <summary>The CPU importers: raylib's image and font decoders, C# glTF/OBJ, default font and meshes.</summary>
    internal override IAssetImporters? CreateImporters() => Sdl3Importers.Instance;
}
