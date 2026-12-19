namespace Yeti.Backend.Sdl3;

/// <summary>
/// The SDL3 backend: an SDL3 window and input, and SDL's GPU API on Vulkan (Windows and Linux). Opt in with
/// <c>WindowConfig.Backend = Sdl3Backend.Create()</c>; raylib stays the default (D-074).
/// </summary>
/// <remarks>
/// Work in progress during M20: the window, input and GPU device are not implemented yet, and a client built on this
/// backend fails at start-up with a <see cref="NotImplementedException"/> naming the M20 step that adds them.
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
    /// <exception cref="NotImplementedException">Until M20 steps P1 (platform) and G1 (GPU device) land.</exception>
    internal override IPlatform CreatePlatform() => throw NotYet("P1 (the SDL3 window, input and platform) and G1 (the SDL_gpu device)");

    /// <summary>The CPU importers (M20 I1): raylib's image and font decoders, C# glTF/OBJ, default font and meshes.</summary>
    internal override IAssetImporters? CreateImporters() => Sdl3Importers.Instance;

    /// <summary>The exception a part of the backend that a later M20 step adds throws until then.</summary>
    internal static NotImplementedException NotYet(string step) =>
        new($"M20 step {step} is not implemented yet: the SDL3 backend can't run a client. Leave WindowConfig.Backend null (raylib) for now.");
}
